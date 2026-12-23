using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace ShiroBot.Hosting.Logging;

/// <summary>Called under HostLogHub's lock; daily JSONL files, bounded reverse history reads.</summary>
internal sealed class LocalLogStore : IDisposable
{
    internal const long SegmentBytes = 8 * 1024 * 1024;
    private const int MaxLineBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider _clock;
    private readonly string _directory;
    private readonly Writer _runtime = new("shirobot-");
    private readonly Writer _login = new("api-login-", omitFirstNumber: true);
    private readonly Segment[] _previousRuntime;
    private long _lastWriteTicks;

    private readonly record struct Segment(string Path, DateTime Date, long Length);

    private sealed class Writer(string prefix, bool omitFirstNumber = false) : IDisposable
    {
        internal string Prefix { get; } = prefix;
        internal bool OmitFirstNumber { get; } = omitFirstNumber;
        internal DateTime Date { get; set; }
        internal FileStream? Stream { get; set; }

        public void Dispose()
        {
            var stream = Stream;
            Stream = null;
            stream?.Dispose();
        }
    }

    // The public timestamp has second precision. Break ties across files without exposing
    // the in-process SSE sequence. Old JSONL records deserialize with zero ticks.
    private readonly record struct StoredEntry(long WriteTicks, string Time, string Source, string Level, string Message)
    {
        internal HostLogHub.LogEntry ToLogEntry() =>
            new() { Time = Time, Source = Source, Level = Level, Message = Message };
    }

    internal LocalLogStore(string directory, int retentionDays, TimeProvider clock)
    {
        _directory = directory;
        _clock = clock;
        RetentionDays = retentionDays;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Cleanup();
        // Only bytes already present at startup can contain sign-ins from a pre-split host.
        _previousRuntime = CaptureFiles(_runtime, DateTime.MinValue);
    }

    internal int RetentionDays { get; set; }

    public void Dispose()
    {
        try { _runtime.Dispose(); }
        finally { _login.Dispose(); }
    }

    internal void Append(HostLogHub.LogEntry entry)
    {
        var now = _clock.GetLocalNow();
        var today = now.Date;
        var date = DateTime.TryParseExact(entry.Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var recorded)
            ? recorded.Date
            : today;
        if (date < today.AddDays(1 - RetentionDays)) return;
        var writer = IsLogin(entry.Source) ? _login : _runtime;
        if (writer.Stream is null || writer.Date != date || writer.Stream.Length >= SegmentBytes)
            OpenWriter(writer, date);

        _lastWriteTicks = Math.Max(_lastWriteTicks + 1, now.UtcTicks);
        var stored = new StoredEntry(_lastWriteTicks, entry.Time, entry.Source, entry.Level, entry.Message);
        JsonSerializer.Serialize(writer.Stream!, stored, JsonOptions);
        writer.Stream!.WriteByte((byte)'\n');
    }

    private static bool IsLogin(string source) =>
        source.Equals(HostLogHub.LogSourceKind.Login, StringComparison.OrdinalIgnoreCase);

    internal void Flush()
    {
        _runtime.Stream?.Flush();
        _login.Stream?.Flush();
    }

    private void OpenWriter(Writer writer, DateTime today)
    {
        writer.Dispose();
        Cleanup();
        var latest = Files(writer).Where(file => file.Date == today)
            .OrderByDescending(file => file.Sequence).FirstOrDefault();
        var path = latest.Path;
        if (path is null || new FileInfo(path).Length >= SegmentBytes)
        {
            var sequence = path is null ? 0 : latest.Sequence + 1;
            var suffix = writer.OmitFirstNumber && sequence == 0 ? "" : FormattableString.Invariant($"-{sequence:D6}");
            path = Path.Combine(_directory, FormattableString.Invariant($"{writer.Prefix}{today:yyyyMMdd}{suffix}.jsonl"));
        }
        var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096);
        writer.Stream = stream;
        writer.Date = today;
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var length = stream.Length;
        // A crash can leave an incomplete final record. Keep it on its own line so it
        // cannot corrupt the next record; reverse readers skip malformed records.
        if (length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
            {
                stream.Seek(0, SeekOrigin.End);
                stream.WriteByte((byte)'\n');
            }
        }

        stream.Seek(0, SeekOrigin.End);
    }

    internal HostLogHub.LogEntry[] ReadHistory(string source, int tail)
    {
        return CaptureHistory(source, tail)();
    }

    internal Func<HostLogHub.LogEntry[]> CaptureHistory(string source, int tail)
    {
        if (tail == 0) return () => [];
        Flush();
        var cutoff = _clock.GetLocalNow().Date.AddDays(1 - RetentionDays);
        var all = source.Equals("all", StringComparison.OrdinalIgnoreCase);
        var loginOnly = IsLogin(source);
        var runtime = loginOnly ? _previousRuntime.Where(file => file.Date >= cutoff).ToArray() : CaptureFiles(_runtime, cutoff);
        var login = all || loginOnly ? CaptureFiles(_login, cutoff) : [];

        return () =>
        {
            var signIns = ReadSnapshot(login, source, tail);
            var entries = ReadSnapshot(runtime, source, loginOnly ? tail - signIns.Count : tail, legacyOnly: loginOnly);
            IEnumerable<StoredEntry> history = entries.Concat(signIns);
            if (all && entries.Count != 0 && signIns.Count != 0)
                history = history.OrderBy(entry => entry.Time, StringComparer.Ordinal)
                    .ThenBy(entry => entry.WriteTicks).TakeLast(tail);
            return [.. history.Select(entry => entry.ToLogEntry())];
        };
    }

    private Segment[] CaptureFiles(Writer writer, DateTime cutoff) =>
        [.. Files(writer).Where(file => file.Date >= cutoff)
            .OrderByDescending(file => file.Date).ThenByDescending(file => file.Sequence)
            .Select(file => new Segment(file.Path, file.Date, new FileInfo(file.Path).Length))];

    private static List<StoredEntry> ReadSnapshot(Segment[] files, string source, int tail,
        bool legacyOnly = false)
    {
        if (tail == 0 || files.Length == 0) return [];
        var result = new List<StoredEntry>(tail);
        var buffer = new byte[8192];
        foreach (var file in files)
        {
            FileStream stream;
            try { stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (FileNotFoundException) { continue; } // Retention may delete a captured file.
            using var owned = stream;
            // New segments start with writeTicks. Skip scanning the entire file when
            // looking for old mixed logs. An unrecognized header just takes the slow path.
            if (legacyOnly && buffer.AsSpan(0, stream.Read(buffer)).StartsWith("{\"writeTicks\":"u8)) continue;
            var line = new List<byte>(256);
            var oversized = false;
            var position = Math.Min(file.Length, stream.Length);
            while (position > 0)
            {
                var count = (int)Math.Min(buffer.Length, position);
                position -= count;
                stream.Position = position;
                stream.ReadExactly(buffer.AsSpan(0, count));
                for (var i = count - 1; i >= 0; i--)
                    if (buffer[i] == '\n')
                    {
                        if (!oversized && TryReadLine(line, source, out var entry)) result.Add(entry);
                        line.Clear();
                        oversized = false;
                        if (result.Count == tail) return Chronological(result);
                    }
                    else if (!oversized)
                    {
                        if (line.Count < MaxLineBytes)
                        {
                            line.Add(buffer[i]);
                        }
                        else
                        {
                            line.Clear();
                            oversized = true;
                        }
                    }
            }

            if (!oversized && TryReadLine(line, source, out var first)) result.Add(first);
            if (result.Count == tail) return Chronological(result);
        }

        return Chronological(result);
    }

    private static bool TryReadLine(List<byte> reversed, string source, out StoredEntry entry)
    {
        entry = default;
        if (reversed.Count == 0) return false;
        CollectionsMarshal.AsSpan(reversed).Reverse();
        try
        {
            entry = JsonSerializer.Deserialize<StoredEntry>(CollectionsMarshal.AsSpan(reversed), JsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(entry.Time) &&
               !string.IsNullOrWhiteSpace(entry.Message) &&
               (source.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                source.Equals(entry.Source, StringComparison.OrdinalIgnoreCase));
    }

    private static List<StoredEntry> Chronological(List<StoredEntry> entries)
    {
        entries.Reverse();
        return entries;
    }

    internal void Cleanup()
    {
        var cutoff = _clock.GetLocalNow().Date.AddDays(1 - RetentionDays);
        Cleanup(_runtime, cutoff);
        Cleanup(_login, cutoff);
    }

    private void Cleanup(Writer writer, DateTime cutoff)
    {
        if (writer.Date < cutoff) writer.Dispose();
        foreach (var file in Files(writer))
            if (file.Date < cutoff)
                File.Delete(file.Path);
    }

    private IEnumerable<(string Path, DateTime Date, int Sequence)> Files(Writer writer)
    {
        foreach (var path in Directory.EnumerateFiles(_directory, writer.Prefix + "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(path).AsSpan(writer.Prefix.Length);
            var sequence = 0;
            // Also recognize the original numbered first segment of a login log.
            if (name.Length == 15 && name[8] == '-')
            {
                if (!int.TryParse(name[9..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence)) continue;
            }
            else if (!writer.OmitFirstNumber || name.Length != 8) continue;
            if (!DateTime.TryParseExact(name[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date)) continue;
            yield return (path, date, sequence);
        }
    }
}
