using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using ShiroBot.Hosting.Events;
using ShiroBot.SDK.Models;
using Channel = ShiroBot.SDK.Models.Channel;

namespace ShiroBot.Hosting.Runtime;

/// <summary>
///     Tracks per-instance, per-channel message frequency buckets (persisted daily under the host cache directory)
///     and keeps a bounded in-memory ring of recent incoming and outgoing messages for the Dashboard overview.
/// </summary>
internal sealed class MessageActivityStore : IDisposable
{
    private const int BucketHours = 2;
    private const int BucketCount = 24 / BucketHours;
    private const int MaxRecentMessages = 300;
    private const int MaxContentLength = 400;
    private const int MaxRetentionDays = 30;
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly string? _storageDirectory;
    private readonly Lock _lock = new();
    private readonly TimeProvider _clock;
    private readonly List<RecentMessageRecord> _recent = [];
    private readonly Dictionary<string, DailyActivity> _days = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _knownChannelNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _dirtyDates = new(StringComparer.Ordinal);
    private readonly List<System.Threading.Channels.Channel<string>> _subscribers = [];
    private readonly Timer? _flushTimer;
    private bool _recentDirty;
    private bool _disposed;

    internal MessageActivityStore(string? storageDirectory = null, TimeProvider? clock = null)
    {
        _storageDirectory = string.IsNullOrWhiteSpace(storageDirectory) ? null : storageDirectory;
        _clock = clock ?? TimeProvider.System;
        if (_storageDirectory is not null)
        {
            Directory.CreateDirectory(_storageDirectory);
            CleanupOldFiles();
            LoadRecentFromDisk();
            _flushTimer = new Timer(_ => FlushDirty(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        }
    }

    internal static bool TryParseDate(string? value, out string normalized)
    {
        if (DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
        {
            normalized = parsed.ToString(DateFormat, CultureInfo.InvariantCulture);
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    internal void RecordIncoming(MessageEvent message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var adapterId = string.IsNullOrWhiteSpace(message.InstanceId) ? message.Platform : message.InstanceId!;
        var local = message.Timestamp.ToLocalTime();
        if (message.Timestamp == default) local = _clock.GetLocalNow();

        var dateKey = local.ToString(DateFormat, CultureInfo.InvariantCulture);
        var bucket = Math.Clamp(local.Hour / BucketHours, 0, BucketCount - 1);
        var channelId = message.Channel.Id;
        var channelType = FormatChannelType(message.Channel.Type);
        var channelName = ResolveChannelName(adapterId, channelId, message.Channel.Name, channelType);
        var sender = message.Member?.DisplayName ?? message.Sender.Name ?? message.Sender.Id;
        var content = Truncate(HostEventDispatcher.FormatMessageSegments(message.Segments), MaxContentLength);
        var record = new RecentMessageRecord
        {
            Id = string.IsNullOrWhiteSpace(message.MessageId) ? Guid.NewGuid().ToString("N") : $"in:{adapterId}:{message.MessageId}",
            Date = dateKey,
            AdapterId = adapterId,
            ChannelId = channelId,
            ChannelName = channelName,
            ChannelType = channelType,
            Sender = sender,
            SenderId = message.Sender.Id,
            Avatar = string.IsNullOrWhiteSpace(message.Sender.AvatarUrl) ? null : message.Sender.AvatarUrl,
            Time = local.ToString("HH:mm", CultureInfo.InvariantCulture),
            Timestamp = local.ToString("O", CultureInfo.InvariantCulture),
            Content = content,
            Self = false
        };

        lock (_lock)
        {
            var day = GetOrLoadDayLocked(dateKey);
            var adapter = day.GetOrCreateAdapter(adapterId);
            var channel = adapter.GetOrCreateChannel(channelId, channelName, channelType);
            channel.Buckets[bucket]++;
            channel.LastAt = record.Timestamp;
            if (!string.IsNullOrWhiteSpace(message.Channel.Name))
                channel.Name = message.Channel.Name!;
            _dirtyDates.Add(dateKey);
            AppendRecentLocked(record);
            NotifySubscribersLocked(dateKey, adapterId, channelId);
        }
    }

    internal void RecordOutgoing(
        string adapterId,
        Channel channel,
        IReadOnlyList<MessageSegment> segments,
        SentMessage sent,
        User? selfUser)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(sent);
        if (!sent.IsSuccess || string.IsNullOrWhiteSpace(adapterId)) return;

        var local = sent.Timestamp is { } ts && ts != default ? ts.ToLocalTime() : _clock.GetLocalNow();
        var dateKey = local.ToString(DateFormat, CultureInfo.InvariantCulture);
        var channelId = channel.Id;
        var channelType = FormatChannelType(channel.Type);
        var channelName = ResolveChannelName(adapterId, channelId, channel.Name, channelType);
        var senderId = selfUser?.Id ?? adapterId;
        var senderName = string.IsNullOrWhiteSpace(selfUser?.Name) ? adapterId : selfUser!.Name!;
        var content = Truncate(HostEventDispatcher.FormatMessageSegments(segments), MaxContentLength);
        var record = new RecentMessageRecord
        {
            Id = string.IsNullOrWhiteSpace(sent.MessageId)
                ? $"out:{adapterId}:{Guid.NewGuid():N}"
                : $"out:{adapterId}:{sent.MessageId}",
            Date = dateKey,
            AdapterId = adapterId,
            ChannelId = channelId,
            ChannelName = channelName,
            ChannelType = channelType,
            Sender = senderName,
            SenderId = senderId,
            Avatar = string.IsNullOrWhiteSpace(selfUser?.AvatarUrl) ? null : selfUser!.AvatarUrl,
            Time = local.ToString("HH:mm", CultureInfo.InvariantCulture),
            Timestamp = local.ToString("O", CultureInfo.InvariantCulture),
            Content = content,
            Self = true
        };

        lock (_lock)
        {
            var day = GetOrLoadDayLocked(dateKey);
            var adapter = day.GetOrCreateAdapter(adapterId);
            var entry = adapter.GetOrCreateChannel(channelId, channelName, channelType);
            if (string.IsNullOrWhiteSpace(entry.LastAt) ||
                string.CompareOrdinal(record.Timestamp, entry.LastAt) > 0)
                entry.LastAt = record.Timestamp;
            if (!string.IsNullOrWhiteSpace(channel.Name))
                entry.Name = channel.Name!;
            _dirtyDates.Add(dateKey);
            AppendRecentLocked(record);
            NotifySubscribersLocked(dateKey, adapterId, channelId);
        }
    }

    internal ActivitySnapshot Query(
        string? date,
        string? adapterId,
        string? channelId,
        int limit,
        IReadOnlyDictionary<string, AdapterAccountSnapshot>? accounts = null,
        IReadOnlyDictionary<string, IReadOnlyList<(string Id, string? Name)>>? extraGroups = null)
    {
        var todayKey = _clock.GetLocalNow().ToString(DateFormat, CultureInfo.InvariantCulture);
        var dateKey = TryParseDate(date, out var parsedDate) ? parsedDate : todayKey;
        var clampedLimit = Math.Clamp(limit <= 0 ? 10 : limit, 1, 50);
        var filterAdapter = string.IsNullOrWhiteSpace(adapterId) ||
                            string.Equals(adapterId, "all", StringComparison.OrdinalIgnoreCase)
            ? null
            : adapterId.Trim();
        var filterChannel = string.IsNullOrWhiteSpace(channelId) ? null : channelId.Trim();

        lock (_lock)
        {
            var availableDates = GetAvailableDatesLocked(todayKey);
            var day = GetOrLoadDayLocked(dateKey);

            // Build adapter summaries from persisted day data + currently known/running accounts + optional group lists.
            var adapterIds = new HashSet<string>(day.Adapters.Keys, StringComparer.OrdinalIgnoreCase);
            if (accounts is not null)
                foreach (var id in accounts.Keys)
                    adapterIds.Add(id);
            if (extraGroups is not null)
                foreach (var id in extraGroups.Keys)
                    adapterIds.Add(id);

            var adapterSummaries = new List<AdapterActivitySummary>(adapterIds.Count);
            foreach (var id in adapterIds.OrderBy(item => item, StringComparer.OrdinalIgnoreCase))
            {
                day.Adapters.TryGetValue(id, out var adapterDay);
                AdapterAccountSnapshot? account = null;
                accounts?.TryGetValue(id, out account);

                var channelMap = new Dictionary<string, ChannelActivitySummary>(StringComparer.Ordinal);
                long adapterTotal = 0;
                if (adapterDay is not null)
                {
                    foreach (var (cid, ch) in adapterDay.Channels)
                    {
                        var chTotal = ch.Buckets.Sum(static count => (long)count);
                        adapterTotal += chTotal;
                        channelMap[cid] = new ChannelActivitySummary(
                            cid,
                            string.IsNullOrWhiteSpace(ch.Name) ? cid : ch.Name,
                            string.IsNullOrWhiteSpace(ch.Type) ? "group" : ch.Type,
                            chTotal,
                            ch.LastAt);
                    }
                }

                if (extraGroups is not null && extraGroups.TryGetValue(id, out var groups))
                {
                    foreach (var (gid, gname) in groups)
                    {
                        if (channelMap.TryGetValue(gid, out var existing))
                        {
                            if (existing.Name == gid && !string.IsNullOrWhiteSpace(gname))
                                channelMap[gid] = existing with { Name = gname! };
                            continue;
                        }

                        channelMap[gid] = new ChannelActivitySummary(
                            gid,
                            string.IsNullOrWhiteSpace(gname) ? gid : gname!,
                            "group",
                            0,
                            null);
                    }
                }

                var orderedChannels = channelMap.Values
                    .OrderByDescending(ch => ch.Total)
                    .ThenByDescending(ch => ch.LastAt ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(ch => ch.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                adapterSummaries.Add(new AdapterActivitySummary(
                    id,
                    account?.UserId,
                    account?.Name,
                    account?.AvatarUrl,
                    account?.Platform,
                    adapterTotal,
                    orderedChannels));
            }

            // Compute 12-bucket series for the active filter.
            var buckets = new int[BucketCount];
            foreach (var (aid, adapterDay) in day.Adapters)
            {
                if (filterAdapter is not null && !string.Equals(aid, filterAdapter, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var (cid, ch) in adapterDay.Channels)
                {
                    if (filterChannel is not null && !string.Equals(cid, filterChannel, StringComparison.Ordinal))
                        continue;
                    for (var i = 0; i < BucketCount && i < ch.Buckets.Length; i++)
                        buckets[i] += ch.Buckets[i];
                }
            }

            var bucketSnapshots = new BucketSnapshot[BucketCount];
            long total = 0;
            for (var i = 0; i < BucketCount; i++)
            {
                var startHour = i * BucketHours;
                var endHour = startHour + BucketHours;
                total += buckets[i];
                bucketSnapshots[i] = new BucketSnapshot(
                    $"{startHour:00}:00",
                    $"{endHour:00}:00",
                    buckets[i]);
            }

            // Collect the newest `clampedLimit` messages, then reverse to chronological order (oldest top, newest bottom).
            var messages = new List<RecentMessageSnapshot>(Math.Min(clampedLimit, _recent.Count));
            for (var i = _recent.Count - 1; i >= 0 && messages.Count < clampedLimit; i--)
            {
                var item = _recent[i];
                if (!string.Equals(item.Date, dateKey, StringComparison.Ordinal)) continue;
                if (filterAdapter is not null &&
                    !string.Equals(item.AdapterId, filterAdapter, StringComparison.OrdinalIgnoreCase)) continue;
                if (filterChannel is not null && !string.Equals(item.ChannelId, filterChannel, StringComparison.Ordinal))
                    continue;

                // Prefer the latest known channel name if the message was recorded before enrichment.
                var resolvedName = _knownChannelNames.TryGetValue(ChannelKey(item.AdapterId, item.ChannelId), out var known)
                    ? known
                    : item.ChannelName;
                messages.Add(new RecentMessageSnapshot(
                    item.Id,
                    item.AdapterId,
                    item.ChannelId,
                    resolvedName,
                    item.ChannelType,
                    item.Sender,
                    item.SenderId,
                    item.Avatar,
                    item.Time,
                    item.Timestamp,
                    item.Content,
                    item.Self));
            }

            messages.Reverse();

            return new ActivitySnapshot(
                dateKey,
                availableDates,
                total,
                bucketSnapshots,
                adapterSummaries,
                messages);
        }
    }

    internal (long Total, int[] Buckets) GetTodayBucketsSnapshot()
    {
        var todayKey = _clock.GetLocalNow().ToString(DateFormat, CultureInfo.InvariantCulture);
        lock (_lock)
        {
            var day = GetOrLoadDayLocked(todayKey);
            var buckets = new int[BucketCount];
            long total = 0;
            foreach (var adapter in day.Adapters.Values)
                foreach (var ch in adapter.Channels.Values)
                    for (var i = 0; i < BucketCount && i < ch.Buckets.Length; i++)
                    {
                        buckets[i] += ch.Buckets[i];
                        total += ch.Buckets[i];
                    }

            return (total, buckets);
        }
    }

    internal void FlushDirty()
    {
        if (_storageDirectory is null) return;
        List<(string DateKey, DailyActivity Snapshot)> toWrite = [];
        List<RecentMessageRecord>? recentSnapshot = null;
        lock (_lock)
        {
            if (_dirtyDates.Count == 0 && !_recentDirty) return;
            foreach (var dateKey in _dirtyDates)
                if (_days.TryGetValue(dateKey, out var day))
                    toWrite.Add((dateKey, day.Clone()));
            _dirtyDates.Clear();
            if (_recentDirty)
            {
                recentSnapshot = [.. _recent];
                _recentDirty = false;
            }
        }

        foreach (var (dateKey, snapshot) in toWrite)
        {
            try
            {
                var target = Path.Combine(_storageDirectory, $"{dateKey}.json");
                var temp = $"{target}.{Guid.NewGuid():N}.tmp";
                var json = JsonSerializer.Serialize(snapshot, JsonOptions);
                File.WriteAllText(temp, json);
                File.Move(temp, target, overwrite: true);
            }
            catch
            {
                // Best-effort persistence: re-mark dirty so the next flush retries.
                lock (_lock)
                {
                    _dirtyDates.Add(dateKey);
                }
            }
        }

        if (recentSnapshot is not null)
        {
            try
            {
                var target = Path.Combine(_storageDirectory, "recent.json");
                var temp = $"{target}.{Guid.NewGuid():N}.tmp";
                var json = JsonSerializer.Serialize(recentSnapshot, JsonOptions);
                File.WriteAllText(temp, json);
                File.Move(temp, target, overwrite: true);
            }
            catch
            {
                lock (_lock)
                {
                    _recentDirty = true;
                }
            }
        }
    }

    internal async Task StreamAsync(Stream output, CancellationToken cancellationToken,
        TimeSpan? keepAliveInterval = null)
    {
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stopped.Token;
        var channel = System.Threading.Channels.Channel.CreateBounded<string>(new BoundedChannelOptions(64)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        lock (_lock)
        {
            if (_disposed) return;
            _subscribers.Add(channel);
        }

        try
        {
            await WriteSseAsync(output, "{\"type\":\"connected\"}", token).ConfigureAwait(false);
            using var keepAlive = new PeriodicTimer(keepAliveInterval ?? TimeSpan.FromSeconds(15));
            var readTask = channel.Reader.WaitToReadAsync(token).AsTask();
            var pingTask = keepAlive.WaitForNextTickAsync(token).AsTask();
            while (!token.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(readTask, pingTask).ConfigureAwait(false);
                if (completed == readTask)
                {
                    if (!await readTask.ConfigureAwait(false)) break;
                    while (channel.Reader.TryRead(out var payload))
                        await WriteSseAsync(output, payload, token).ConfigureAwait(false);
                    readTask = channel.Reader.WaitToReadAsync(token).AsTask();
                }
                else
                {
                    if (!await pingTask.ConfigureAwait(false)) break;
                    await WriteRawSseAsync(output, ": ping\n\n", token).ConfigureAwait(false);
                    pingTask = keepAlive.WaitForNextTickAsync(token).AsTask();
                }
            }
        }
        finally
        {
            lock (_lock)
            {
                _subscribers.Remove(channel);
            }
            channel.Writer.TryComplete();
            await stopped.CancelAsync().ConfigureAwait(false);
        }
    }

    private void NotifySubscribersLocked(string dateKey, string adapterId, string channelId)
    {
        if (_subscribers.Count == 0) return;
        var payload = JsonSerializer.Serialize(new
        {
            type = "update",
            date = dateKey,
            adapter_id = adapterId,
            channel_id = channelId
        }, JsonOptions);
        foreach (var subscriber in _subscribers)
            subscriber.Writer.TryWrite(payload);
    }

    private static Task WriteSseAsync(Stream output, string json, CancellationToken cancellationToken) =>
        WriteRawSseAsync(output, $"data: {json}\n\n", cancellationToken);

    private static async Task WriteRawSseAsync(Stream output, string frame, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var bytes = Encoding.UTF8.GetBytes(frame);
        await output.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
        await output.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _flushTimer?.Dispose();
        lock (_lock)
        {
            foreach (var subscriber in _subscribers)
                subscriber.Writer.TryComplete();
            _subscribers.Clear();
        }
        FlushDirty();
    }

    private string ResolveChannelName(string adapterId, string channelId, string? suppliedName, string channelType)
    {
        var key = ChannelKey(adapterId, channelId);
        if (!string.IsNullOrWhiteSpace(suppliedName) && suppliedName != channelId)
        {
            lock (_lock)
            {
                _knownChannelNames[key] = suppliedName!;
            }

            return suppliedName!;
        }

        lock (_lock)
        {
            if (_knownChannelNames.TryGetValue(key, out var cached) && !string.IsNullOrWhiteSpace(cached))
                return cached;
        }

        return channelType == "direct" ? $"私聊 {channelId}" : channelId;
    }

    private void AppendRecentLocked(RecentMessageRecord record)
    {
        _recent.Add(record);
        if (_recent.Count > MaxRecentMessages)
            _recent.RemoveRange(0, _recent.Count - MaxRecentMessages);
        _recentDirty = true;
    }

    private void LoadRecentFromDisk()
    {
        if (_storageDirectory is null) return;
        var path = Path.Combine(_storageDirectory, "recent.json");
        if (!File.Exists(path)) return;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<List<RecentMessageRecord>>(json, JsonOptions);
            if (parsed is null || parsed.Count == 0) return;
            lock (_lock)
            {
                var start = Math.Max(0, parsed.Count - MaxRecentMessages);
                for (var i = start; i < parsed.Count; i++)
                {
                    var item = parsed[i];
                    _recent.Add(item);
                    if (!string.IsNullOrWhiteSpace(item.ChannelName) && item.ChannelName != item.ChannelId)
                        _knownChannelNames.TryAdd(ChannelKey(item.AdapterId, item.ChannelId), item.ChannelName);
                }
            }
        }
        catch
        {
            // Ignore unreadable cache file and start with an empty recent list.
        }
    }

    private DailyActivity GetOrLoadDayLocked(string dateKey)
    {
        if (_days.TryGetValue(dateKey, out var existing)) return existing;
        var loaded = TryLoadDayFromDisk(dateKey) ?? new DailyActivity();
        _days[dateKey] = loaded;
        foreach (var (aid, adapter) in loaded.Adapters)
            foreach (var (cid, ch) in adapter.Channels)
                if (!string.IsNullOrWhiteSpace(ch.Name) && ch.Name != cid)
                    _knownChannelNames.TryAdd(ChannelKey(aid, cid), ch.Name);
        return loaded;
    }

    private DailyActivity? TryLoadDayFromDisk(string dateKey)
    {
        if (_storageDirectory is null) return null;
        var path = Path.Combine(_storageDirectory, $"{dateKey}.json");
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path);
            var parsed = JsonSerializer.Deserialize<DailyActivity>(json, JsonOptions);
            if (parsed is null) return null;
            parsed.NormalizeBuckets();
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private string[] GetAvailableDatesLocked(string todayKey)
    {
        var dates = new HashSet<string>(StringComparer.Ordinal) { todayKey };
        foreach (var key in _days.Keys) dates.Add(key);
        if (_storageDirectory is not null && Directory.Exists(_storageDirectory))
        {
            foreach (var file in Directory.EnumerateFiles(_storageDirectory, "*.json"))
            {
                var stem = Path.GetFileNameWithoutExtension(file);
                if (TryParseDate(stem, out var valid)) dates.Add(valid);
            }
        }

        return [.. dates.OrderByDescending(static d => d, StringComparer.Ordinal)];
    }

    private void CleanupOldFiles()
    {
        if (_storageDirectory is null || !Directory.Exists(_storageDirectory)) return;
        var cutoff = _clock.GetLocalNow().Date.AddDays(-MaxRetentionDays);
        foreach (var file in Directory.EnumerateFiles(_storageDirectory, "*.json"))
        {
            var stem = Path.GetFileNameWithoutExtension(file);
            if (DateTime.TryParseExact(stem, DateFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var fileDate) && fileDate < cutoff)
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Ignore best-effort cleanup failures.
                }
            }
        }
    }

    private static string ChannelKey(string adapterId, string channelId) => $"{adapterId}\0{channelId}";

    private static string FormatChannelType(ChannelType type) => type switch
    {
        ChannelType.Direct => "direct",
        ChannelType.Group => "group",
        ChannelType.Thread => "thread",
        _ => "other"
    };

    private static string Truncate(string text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLength) return text;
        return text[..(maxLength - 1)] + "…";
    }

    internal sealed record AdapterAccountSnapshot(string Id, string? UserId, string? Name, string? AvatarUrl, string? Platform);

    internal sealed record BucketSnapshot(
        [property: JsonPropertyName("start_time")] string StartTime,
        [property: JsonPropertyName("end_time")] string EndTime,
        [property: JsonPropertyName("count")] int Count);

    internal sealed record ChannelActivitySummary(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("total")] long Total,
        [property: JsonPropertyName("last_at")] string? LastAt);

    internal sealed record AdapterActivitySummary(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("user_id")] string? UserId,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("avatar")] string? Avatar,
        [property: JsonPropertyName("platform")] string? Platform,
        [property: JsonPropertyName("total")] long Total,
        [property: JsonPropertyName("channels")] IReadOnlyList<ChannelActivitySummary> Channels);

    internal sealed record RecentMessageSnapshot(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("adapter_id")] string AdapterId,
        [property: JsonPropertyName("channel_id")] string ChannelId,
        [property: JsonPropertyName("channel_name")] string ChannelName,
        [property: JsonPropertyName("channel_type")] string ChannelType,
        [property: JsonPropertyName("sender")] string Sender,
        [property: JsonPropertyName("sender_id")] string SenderId,
        [property: JsonPropertyName("avatar")] string? Avatar,
        [property: JsonPropertyName("time")] string Time,
        [property: JsonPropertyName("timestamp")] string Timestamp,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("self")] bool Self);

    internal sealed record ActivitySnapshot(
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("available_dates")] IReadOnlyList<string> AvailableDates,
        [property: JsonPropertyName("total")] long Total,
        [property: JsonPropertyName("buckets")] IReadOnlyList<BucketSnapshot> Buckets,
        [property: JsonPropertyName("adapters")] IReadOnlyList<AdapterActivitySummary> Adapters,
        [property: JsonPropertyName("messages")] IReadOnlyList<RecentMessageSnapshot> Messages);

    private sealed class RecentMessageRecord
    {
        public string Id { get; init; } = string.Empty;
        public string Date { get; init; } = string.Empty;
        public string AdapterId { get; init; } = string.Empty;
        public string ChannelId { get; init; } = string.Empty;
        public string ChannelName { get; init; } = string.Empty;
        public string ChannelType { get; init; } = "group";
        public string Sender { get; init; } = string.Empty;
        public string SenderId { get; init; } = string.Empty;
        public string? Avatar { get; init; }
        public string Time { get; init; } = string.Empty;
        public string Timestamp { get; init; } = string.Empty;
        public string Content { get; init; } = string.Empty;
        public bool Self { get; init; }
    }

    private sealed class DailyActivity
    {
        public Dictionary<string, AdapterDay> Adapters { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        internal AdapterDay GetOrCreateAdapter(string adapterId)
        {
            if (!Adapters.TryGetValue(adapterId, out var adapter))
            {
                adapter = new AdapterDay();
                Adapters[adapterId] = adapter;
            }

            return adapter;
        }

        internal void NormalizeBuckets()
        {
            foreach (var adapter in Adapters.Values)
                foreach (var ch in adapter.Channels.Values)
                {
                    if (ch.Buckets is null || ch.Buckets.Length != BucketCount)
                    {
                        var resized = new int[BucketCount];
                        if (ch.Buckets is not null)
                            Array.Copy(ch.Buckets, resized, Math.Min(ch.Buckets.Length, BucketCount));
                        ch.Buckets = resized;
                    }
                }
        }

        internal DailyActivity Clone()
        {
            var copy = new DailyActivity();
            foreach (var (aid, adapter) in Adapters)
            {
                var adapterCopy = new AdapterDay();
                foreach (var (cid, ch) in adapter.Channels)
                {
                    var bucketsCopy = new int[BucketCount];
                    Array.Copy(ch.Buckets, bucketsCopy, Math.Min(ch.Buckets.Length, BucketCount));
                    adapterCopy.Channels[cid] = new ChannelDay
                    {
                        Name = ch.Name,
                        Type = ch.Type,
                        LastAt = ch.LastAt,
                        Buckets = bucketsCopy
                    };
                }

                copy.Adapters[aid] = adapterCopy;
            }

            return copy;
        }
    }

    private sealed class AdapterDay
    {
        public Dictionary<string, ChannelDay> Channels { get; set; } = new(StringComparer.Ordinal);

        internal ChannelDay GetOrCreateChannel(string channelId, string channelName, string channelType)
        {
            if (!Channels.TryGetValue(channelId, out var ch))
            {
                ch = new ChannelDay { Name = channelName, Type = channelType };
                Channels[channelId] = ch;
            }

            return ch;
        }
    }

    private sealed class ChannelDay
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = "group";
        public string? LastAt { get; set; }
        public int[] Buckets { get; set; } = new int[BucketCount];
    }
}
