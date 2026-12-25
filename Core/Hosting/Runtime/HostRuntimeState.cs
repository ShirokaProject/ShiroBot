using System.Reflection;
using System.Text.Json.Serialization;
using ShiroBot.Metadata;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Hosting.Runtime;

internal sealed class HostRuntimeState(DateTimeOffset startedAt)
{
    private const int BucketHours = 2;
    private const int BucketCount = 24 / BucketHours;
    private const int MaxEvents = 20;

    /// <summary>Errors are one-off events; the overview stops reporting one after this long.</summary>
    internal static readonly TimeSpan ErrorDisplayDuration = TimeSpan.FromHours(1);

    private readonly Queue<RuntimeEvent> _events = new();

    private readonly Lock _lock = new();
    private readonly int[] _messageBuckets = new int[BucketCount];
    private readonly Dictionary<string, string> _restartReasons = new(StringComparer.Ordinal);
    private RuntimeEvent? _latestError;
    private long _messageCount;

    internal DateTimeOffset StartedAt { get; } = startedAt;
    private string BotVersion { get; } = GetBotVersion();
    private int PluginsCount { get; set; }
    private int ModelsCount { get; set; }
    private string Adapter { get; set; } = "unknown";
    private string AdapterStatus { get; set; } = "disconnected";

    public void SetAdapter(string adapterName, string status)
    {
        lock (_lock)
        {
            Adapter = adapterName;
            AdapterStatus = status;
        }
    }

    public void SetPluginsCount(int count)
    {
        lock (_lock)
        {
            PluginsCount = count;
        }
    }

    public void SetModelsCount(int count)
    {
        lock (_lock)
        {
            ModelsCount = count;
        }
    }

    public void SeedMessageCounts(long total, ReadOnlySpan<int> buckets)
    {
        lock (_lock)
        {
            _messageCount = total;
            Array.Clear(_messageBuckets);
            var count = Math.Min(buckets.Length, _messageBuckets.Length);
            buckets[..count].CopyTo(_messageBuckets);
        }
    }

    public void RecordIncomingMessage(DateTimeOffset? at = null)
    {
        var localTime = (at ?? DateTimeOffset.Now).LocalDateTime;
        var bucket = Math.Clamp(localTime.Hour / BucketHours, 0, BucketCount - 1);

        lock (_lock)
        {
            _messageCount++;
            _messageBuckets[bucket]++;
        }
    }

    public void RecordEvent(string message, string level = "info", DateTimeOffset? at = null)
    {
        var recordedAt = at ?? DateTimeOffset.Now;
        var runtimeEvent = new RuntimeEvent
        {
            Message = message,
            Time = recordedAt.ToString("HH:mm"),
            Level = level,
            RecordedAt = recordedAt
        };

        lock (_lock)
        {
            _events.Enqueue(runtimeEvent);
            while (_events.Count > MaxEvents) _events.Dequeue();

            if (string.Equals(level, "error", StringComparison.OrdinalIgnoreCase)) _latestError = runtimeEvent;
        }
    }

    public void RecommendRestart(string source, string message)
    {
        lock (_lock)
        {
            if (_restartReasons.TryGetValue(source, out var previous) && previous == message) return;
            _restartReasons[source] = message;
            while (_restartReasons.Count > MaxEvents) _restartReasons.Remove(_restartReasons.Keys.First());
        }

        RecordEvent(message, "warning");
    }

    public void ClearRestartRecommendation(string source)
    {
        lock (_lock)
        {
            _restartReasons.Remove(source);
        }
    }

    public object CreateRestartNotice(string? scope = null)
    {
        lock (_lock)
        {
            var reasons = _restartReasons.Where(item => scope is null ||
                                                        (scope == "plugin" &&
                                                         (item.Key.StartsWith("plugin:", StringComparison.Ordinal) ||
                                                          item.Key.StartsWith("plugin-", StringComparison.Ordinal) ||
                                                          item.Key == "shadow-cleanup")) ||
                                                        (scope == "adapter" &&
                                                         (item.Key.StartsWith("adapter:", StringComparison.Ordinal) ||
                                                          item.Key.StartsWith("adapter-", StringComparison.Ordinal))))
                .Select(item => item.Value).ToArray();
            return new { recommended = reasons.Length > 0, reasons };
        }
    }

    /// <summary>The overview's data for plugins; see <see cref="ShiroBot.SDK.Plugin.IBotContext.GetHostStatus" />.</summary>
    public HostStatus CreateHostStatus(DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            ExpireLatestError(now);
            return new HostStatus
            {
                Version = BotVersion,
                SdkAbiVersion = BotMetadataProvider.SdkAbiVersion,
                StartedAt = StartedAt,
                Uptime = (now ?? DateTimeOffset.Now) - StartedAt,
                Runtime = HostEnvironmentInfo.CreateRuntimeInfo(),
                PluginCount = PluginsCount,
                ModelCount = ModelsCount,
                MessageCount = _messageCount,
                MessageFrequency =
                [
                    .. Enumerable.Range(0, BucketCount).Select(i => new MessageFrequencyBucket
                    {
                        Start = new TimeOnly(i * BucketHours, 0),
                        End = new TimeOnly((i + 1) * BucketHours % 24, 0),
                        Count = _messageBuckets[i]
                    })
                ],
                Healthy = _latestError is null,
                LatestError = _latestError?.Message
            };
        }
    }

    private void ExpireLatestError(DateTimeOffset? now)
    {
        if (_latestError is not null && (now ?? DateTimeOffset.Now) - _latestError.RecordedAt >= ErrorDisplayDuration)
            _latestError = null;
    }

    public object CreateOverview(DateTimeOffset? now = null)
    {
        lock (_lock)
        {
            var events = _events.Reverse().ToArray();
            ExpireLatestError(now);
            return new
            {
                runtime = HostEnvironmentInfo.Create(),
                bot_version = BotVersion,
                sdk_abi_version = BotMetadataProvider.SdkAbiVersion,
                uptime_seconds = (long)(DateTimeOffset.UtcNow - StartedAt).TotalSeconds,
                plugins_count = PluginsCount,
                models_count = ModelsCount,
                adapter = Adapter,
                adapter_status = AdapterStatus,
                message_count = _messageCount,
                message_freq = CreateMessageFrequencySnapshot(),
                health_status = _latestError is null ? "正常" : "异常",
                latest_error = _latestError,
                events
            };
        }
    }

    private object[] CreateMessageFrequencySnapshot()
    {
        var result = new object[BucketCount];
        for (var i = 0; i < BucketCount; i++)
        {
            var startHour = i * BucketHours;
            var endHour = startHour + BucketHours;
            result[i] = new
            {
                start_time = $"{startHour:00}:00",
                end_time = $"{endHour:00}:00",
                count = _messageBuckets[i]
            };
        }

        return result;
    }

    private static string GetBotVersion()
    {
        var assembly = typeof(Program).Assembly;
        var informationalVersion =
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion)) return informationalVersion.Split('+', 2)[0];

        return assembly.GetName().Version?.ToString(3) ?? "0.9.5";
    }

    private sealed class RuntimeEvent
    {
        [JsonPropertyName("message")]
        // ReSharper disable once UnusedAutoPropertyAccessor.Local
        public string Message { get; init; } = string.Empty;

        [JsonPropertyName("time")]
        // ReSharper disable once UnusedAutoPropertyAccessor.Local
        public string Time { get; init; } = string.Empty;

        [JsonPropertyName("level")]
        // ReSharper disable once UnusedAutoPropertyAccessor.Local
        public string Level { get; init; } = string.Empty;

        [JsonIgnore] public DateTimeOffset RecordedAt { get; init; }
    }
}
