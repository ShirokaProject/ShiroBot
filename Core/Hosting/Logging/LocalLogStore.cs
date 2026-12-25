using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ShiroBot.Hosting.Logging;

/// <summary>
///     Called under HostLogHub's lock.
///     Active run logs write to <c>latest.jsonl</c> (overflow segments use <c>latest-NNNNNN.jsonl</c>)
///     and archive to <c>yyyyMMdd-N.jsonl</c> on shutdown or next startup.
///     API login audit logs remain in daily <c>api-login-yyyyMMdd.jsonl</c> files.
/// </summary>
internal sealed class LocalLogStore : IDisposable
{
    internal const string ActiveFileName = "latest.jsonl";
    internal const string ActiveRunId = "latest";
    internal const long SegmentBytes = 8 * 1024 * 1024;
    private const string ActiveOverflowPrefix = "latest-";
    private const string LegacyRuntimePrefix = "shirobot-";
    private const int MaxLineBytes = 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly TimeProvider _clock;
    private readonly string _directory;
    private readonly DailyWriter _login = new("api-login-", omitFirstNumber: true);
    private readonly Segment[] _previousLegacyRuntime;
    private FileStream? _activeStream;
    private DateTime _activeStartDate;
    private int _activeRotation;
    private long _lastWriteTicks;

    internal enum DeleteRunResult
    {
        Deleted,
        NotFound,
        Active,
        Invalid
    }

    internal sealed record LogRunInfo(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("active")] bool Active,
        [property: JsonPropertyName("date")] string Date,
        [property: JsonPropertyName("sequence")] int? Sequence,
        [property: JsonPropertyName("started_at")] string? StartedAt,
        [property: JsonPropertyName("last_at")] string? LastAt,
        [property: JsonPropertyName("bytes")] long Bytes,
        [property: JsonPropertyName("label")] string Label);

    private readonly record struct Segment(string Path, DateTime Date, long Length);

    private readonly record struct StoredEntry(long WriteTicks, string Time, string Source, string Level, string Message)
    {
        internal HostLogHub.LogEntry ToLogEntry() =>
            new() { Time = Time, Source = Source, Level = Level, Message = Message };
    }

    private sealed class DailyWriter(string prefix, bool omitFirstNumber = false) : IDisposable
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

    internal LocalLogStore(string directory, int retentionDays, TimeProvider clock)
    {
        _directory = directory;
        _clock = clock;
        RetentionDays = retentionDays;
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Archive any leftover active run from an ungraceful exit before starting a fresh run.
        ArchiveLeftoverActiveFiles();
        Cleanup();
        // Only bytes already present at startup can contain sign-ins from a pre-split host.
        _previousLegacyRuntime = CaptureLegacyRuntimeFiles(DateTime.MinValue);
        _activeStartDate = _clock.GetLocalNow().Date;
    }

    internal int RetentionDays { get; set; }

    public void Dispose()
    {
        try
        {
            CloseActiveStream();
            ArchiveLeftoverActiveFiles();
        }
        finally
        {
            _login.Dispose();
        }
    }

    internal void Append(HostLogHub.LogEntry entry)
    {
        var now = _clock.GetLocalNow();
        var today = now.Date;
        var date = DateTime.TryParseExact(entry.Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var recorded)
            ? recorded.Date
            : today;

        _lastWriteTicks = Math.Max(_lastWriteTicks + 1, now.UtcTicks);
        var stored = new StoredEntry(_lastWriteTicks, entry.Time, entry.Source, entry.Level, entry.Message);

        if (IsLogin(entry.Source))
        {
            if (date < today.AddDays(1 - RetentionDays)) return;
            if (_login.Stream is null || _login.Date != date || _login.Stream.Length >= SegmentBytes)
                OpenDailyWriter(_login, date);
            WriteJsonLine(_login.Stream!, stored);
            return;
        }

        if (_activeStream is null)
            OpenActiveStream(date);
        else if (_activeStream.Length >= SegmentBytes)
            RotateActiveStream();

        WriteJsonLine(_activeStream!, stored);
    }

    private static void WriteJsonLine(FileStream stream, StoredEntry stored)
    {
        JsonSerializer.Serialize(stream, stored, JsonOptions);
        stream.WriteByte((byte)'\n');
    }

    private static bool IsLogin(string source) =>
        source.Equals(HostLogHub.LogSourceKind.Login, StringComparison.OrdinalIgnoreCase);

    internal void Flush()
    {
        _activeStream?.Flush();
        _login.Stream?.Flush();
    }

    private void OpenActiveStream(DateTime startDate)
    {
        CloseActiveStream();
        var path = Path.Combine(_directory, ActiveFileName);
        var stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 4096);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _activeStream = stream;
        _activeStartDate = startDate;
    }

    private void RotateActiveStream()
    {
        CloseActiveStream();
        var activePath = Path.Combine(_directory, ActiveFileName);
        if (File.Exists(activePath))
        {
            var nextSeq = Math.Max(_activeRotation + 1, GetNextActiveOverflowSequence());
            var overflowPath = Path.Combine(_directory,
                FormattableString.Invariant($"{ActiveOverflowPrefix}{nextSeq:D6}.jsonl"));
            File.Move(activePath, overflowPath, overwrite: false);
            _activeRotation = nextSeq;
        }

        OpenActiveStream(_activeStartDate);
    }

    private void CloseActiveStream()
    {
        var stream = _activeStream;
        _activeStream = null;
        if (stream is null) return;
        try { stream.Flush(); }
        finally { stream.Dispose(); }
    }

    private int GetNextActiveOverflowSequence()
    {
        var max = 0;
        foreach (var (_, sequence) in EnumerateActiveOverflowFiles())
            if (sequence > max) max = sequence;
        return max + 1;
    }

    private void ArchiveLeftoverActiveFiles()
    {
        var ordered = EnumerateActiveOverflowFiles()
            .OrderBy(item => item.Sequence)
            .Select(item => item.Path)
            .ToList();

        var activePath = Path.Combine(_directory, ActiveFileName);
        if (File.Exists(activePath)) ordered.Add(activePath);
        if (ordered.Count == 0) return;

        foreach (var path in ordered)
        {
            long length;
            try { length = new FileInfo(path).Length; }
            catch (IOException) { continue; }
            if (length == 0)
            {
                TryDelete(path);
                continue;
            }

            var date = DetectFileDate(path) ?? _clock.GetLocalNow().Date;
            var next = GetNextArchiveSequence(date);
            var target = Path.Combine(_directory, FormattableString.Invariant($"{date:yyyyMMdd}-{next}.jsonl"));
            try
            {
                File.Move(path, target, overwrite: false);
            }
            catch (IOException)
            {
                // If another collision occurred, retry with a higher sequence once.
                var fallback = Path.Combine(_directory,
                    FormattableString.Invariant($"{date:yyyyMMdd}-{next + 1}.jsonl"));
                File.Move(path, fallback, overwrite: false);
            }
        }

        _activeRotation = 0;
    }

    private int GetNextArchiveSequence(DateTime date)
    {
        var max = 0;
        foreach (var item in EnumerateArchivedRunFiles())
            if (item.Date == date && item.Sequence > max)
                max = item.Sequence;
        return max + 1;
    }

    private DateTime? DetectFileDate(string path)
    {
        var first = ReadFirstTimestamp(path);
        if (first is { Length: >= 10 } &&
            DateTime.TryParseExact(first.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed))
            return parsed.Date;

        try { return File.GetLastWriteTime(path).Date; }
        catch (IOException) { return null; }
    }

    private void OpenDailyWriter(DailyWriter writer, DateTime today)
    {
        writer.Dispose();
        Cleanup();
        var latest = EnumerateDailyFiles(writer).Where(file => file.Date == today)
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
        if (stream.Length > 0)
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

    internal HostLogHub.LogEntry[] ReadHistory(string source, int tail, bool currentRunOnly = false)
    {
        return CaptureHistory(source, tail, currentRunOnly)();
    }

    internal Func<HostLogHub.LogEntry[]> CaptureHistory(string source, int tail, bool currentRunOnly = false)
    {
        if (tail == 0) return () => [];
        Flush();
        var cutoff = _clock.GetLocalNow().Date.AddDays(1 - RetentionDays);
        var all = source.Equals("all", StringComparison.OrdinalIgnoreCase);
        var loginOnly = IsLogin(source);

        if (loginOnly)
        {
            var loginFiles = CaptureDailyFiles(_login, cutoff);
            var legacyRuntime = _previousLegacyRuntime.Where(file => file.Date >= cutoff).ToArray();
            return () =>
            {
                var signIns = ReadSnapshot(loginFiles, source, tail);
                var legacyEntries = ReadSnapshot(legacyRuntime, source, tail - signIns.Count, legacyOnly: true);
                return [.. legacyEntries.Concat(signIns).Select(entry => entry.ToLogEntry())];
            };
        }

        var active = CaptureActiveRunFiles();
        var archived = currentRunOnly ? [] : CaptureArchivedAndLegacyFiles(cutoff);
        var login = currentRunOnly || !all ? [] : CaptureDailyFiles(_login, cutoff);
        var minDate = currentRunOnly ? null : cutoff.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        return () =>
        {
            var runtimeFiles = active.Concat(archived).ToArray();
            var entries = ReadSnapshot(runtimeFiles, source, tail, minDate: minDate);
            var signIns = ReadSnapshot(login, source, tail, minDate: minDate);
            IEnumerable<StoredEntry> history = entries.Concat(signIns);
            if (login.Length != 0 && entries.Count != 0 && signIns.Count != 0)
                history = history.OrderBy(entry => entry.Time, StringComparer.Ordinal)
                    .ThenBy(entry => entry.WriteTicks).TakeLast(tail);
            return [.. history.Select(entry => entry.ToLogEntry())];
        };
    }

    internal Func<LogRunInfo[]> CaptureRuns()
    {
        Flush();
        var cutoff = _clock.GetLocalNow().Date.AddDays(1 - RetentionDays);
        var active = CaptureActiveRunFiles();
        var archived = EnumerateArchivedRunFiles()
            .Where(item => item.Date >= cutoff)
            .OrderByDescending(item => item.Date)
            .ThenByDescending(item => item.Sequence)
            .Select(item => (item.Path, item.Date, item.Sequence, Id: FormattableString.Invariant($"{item.Date:yyyyMMdd}-{item.Sequence}"), Legacy: false))
            .Concat(EnumerateDailyFiles(LegacyRuntimePrefix, omitFirstNumber: false)
                .Where(item => item.Date >= cutoff)
                .OrderByDescending(item => item.Date)
                .ThenByDescending(item => item.Sequence)
                .Select(item => (item.Path, item.Date, item.Sequence, Id: Path.GetFileNameWithoutExtension(item.Path), Legacy: true)))
            .ToArray();

        return () =>
        {
            var list = new List<LogRunInfo>(archived.Length + 1);
            if (active.Length > 0)
            {
                var orderedActive = active.Reverse().ToArray();
                var totalBytes = orderedActive.Sum(seg => seg.Length);
                var startedAt = ReadFirstTimestamp(orderedActive[0].Path);
                var lastAt = ReadLastTimestamp(orderedActive[^1].Path);
                var displayDate = DateFromTimestamp(startedAt) ?? _activeStartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                list.Add(new LogRunInfo(ActiveRunId, true, displayDate, null, startedAt, lastAt, totalBytes, "当前运行"));
            }

            foreach (var item in archived)
            {
                long bytes;
                try { bytes = new FileInfo(item.Path).Length; }
                catch (IOException) { continue; }
                if (bytes == 0) continue;
                var startedAt = ReadFirstTimestamp(item.Path);
                var lastAt = ReadLastTimestamp(item.Path);
                var dateText = item.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var label = item.Legacy ? $"{dateText} (旧日志 #{item.Sequence})" : $"{dateText} #{item.Sequence}";
                list.Add(new LogRunInfo(item.Id, false, dateText, item.Sequence, startedAt, lastAt, bytes, label));
            }

            return [.. list];
        };
    }

    internal Func<HostLogHub.LogEntry[]?> CaptureRunEntries(string runId, string source, int limit)
    {
        Flush();
        Segment[]? segments = ResolveRunSegments(runId);
        if (segments is null) return () => null;
        return () =>
        {
            var entries = ReadSnapshot(segments, source, Math.Clamp(limit, 1, HostLogHub.MaxAllHistory));
            return [.. entries.Select(entry => entry.ToLogEntry())];
        };
    }

    internal DeleteRunResult DeleteRun(string runId)
    {
        if (!IsSafeRunId(runId)) return DeleteRunResult.Invalid;
        if (string.Equals(runId, ActiveRunId, StringComparison.OrdinalIgnoreCase))
            return DeleteRunResult.Active;

        var path = Path.Combine(_directory, runId + ".jsonl");
        if (!File.Exists(path)) return DeleteRunResult.NotFound;

        File.Delete(path);
        return DeleteRunResult.Deleted;
    }

    private Segment[]? ResolveRunSegments(string runId)
    {
        if (string.Equals(runId, ActiveRunId, StringComparison.OrdinalIgnoreCase))
            return CaptureActiveRunFiles();

        var path = Path.Combine(_directory, runId + ".jsonl");
        if (!IsSafeRunId(runId) || !File.Exists(path)) return null;

        try
        {
            var info = new FileInfo(path);
            return [new Segment(path, DateTime.MinValue, info.Length)];
        }
        catch (IOException)
        {
            return null;
        }
    }

    internal static bool IsSafeRunId(string runId)
    {
        if (string.Equals(runId, ActiveRunId, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(runId)) return false;
        if (TryParseArchivedRunName(runId.AsSpan(), out _, out _)) return true;

        // Legacy run: shirobot-yyyyMMdd-NNNNNN
        if (runId.StartsWith(LegacyRuntimePrefix, StringComparison.Ordinal) &&
            runId.Length == LegacyRuntimePrefix.Length + 15)
        {
            var body = runId.AsSpan(LegacyRuntimePrefix.Length);
            return body[8] == '-' &&
                   DateTime.TryParseExact(body[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                   int.TryParse(body[9..], NumberStyles.None, CultureInfo.InvariantCulture, out _);
        }

        return false;
    }

    private static bool TryParseArchivedRunName(ReadOnlySpan<char> fileName, out DateTime date, out int sequence)
    {
        date = default;
        sequence = 0;
        return fileName.Length >= 10 &&
               fileName[8] == '-' &&
               DateTime.TryParseExact(fileName[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date) &&
               int.TryParse(fileName[9..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence) &&
               sequence > 0;
    }

    internal Func<HostLogHub.LogEntry[]> CaptureDateEntries(DateTime date, string source, int limit)
    {
        Flush();
        var targetDate = date.Date;
        var all = source.Equals("all", StringComparison.OrdinalIgnoreCase);
        var loginOnly = IsLogin(source);
        var safeLimit = Math.Clamp(limit, 1, HostLogHub.MaxAllHistory);

        var activeFiles = loginOnly ? [] : CaptureActiveRunFiles();
        var sameDayArchived = loginOnly
            ? []
            : EnumerateArchivedRunFiles().Where(f => f.Date == targetDate)
                .OrderByDescending(f => f.Sequence).Select(ToSegment).ToArray();
        // Archived runs are named by their first log's date; an earlier run may have crossed midnight into targetDate.
        var earlierArchived = loginOnly
            ? []
            : EnumerateArchivedRunFiles().Where(f => f.Date < targetDate)
                .OrderByDescending(f => f.Date).ThenByDescending(f => f.Sequence).Select(ToSegment).ToArray();
        var legacyFiles = loginOnly
            ? []
            : EnumerateDailyFiles(LegacyRuntimePrefix, omitFirstNumber: false).Where(f => f.Date == targetDate)
                .OrderByDescending(f => f.Sequence).Select(ToSegment).ToArray();
        var loginFiles = all || loginOnly ? CaptureDailyFiles(_login, targetDate, exactDate: true) : [];

        return () =>
        {
            var matches = new List<StoredEntry>(Math.Min(safeLimit, 512));
            var datePrefix = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (!loginOnly)
            {
                var runtimeFiles = new List<Segment>(activeFiles.Length + sameDayArchived.Length + legacyFiles.Length);
                runtimeFiles.AddRange(activeFiles);
                runtimeFiles.AddRange(sameDayArchived);
                foreach (var segment in earlierArchived)
                {
                    var lastDate = DateFromTimestamp(ReadLastTimestamp(segment.Path));
                    if (lastDate is not null && string.CompareOrdinal(lastDate, datePrefix) >= 0)
                        runtimeFiles.Add(segment);
                }

                runtimeFiles.AddRange(legacyFiles);
                if (runtimeFiles.Count > 0)
                    matches.AddRange(ReadSnapshot([.. runtimeFiles], source, safeLimit, dateFilter: datePrefix));
            }
            if (loginFiles.Length > 0)
                matches.AddRange(ReadSnapshot(loginFiles, source, safeLimit, dateFilter: datePrefix));

            return
            [
                .. matches.OrderBy(entry => entry.Time, StringComparer.Ordinal)
                    .ThenBy(entry => entry.WriteTicks)
                    .TakeLast(safeLimit)
                    .Select(entry => entry.ToLogEntry())
            ];
        };
    }

    private Segment[] CaptureActiveRunFiles()
    {
        var result = new List<Segment>();
        var activePath = Path.Combine(_directory, ActiveFileName);
        if (File.Exists(activePath))
        {
            try { result.Add(new Segment(activePath, _activeStartDate, new FileInfo(activePath).Length)); }
            catch (IOException) { }
        }

        foreach (var (path, _) in EnumerateActiveOverflowFiles().OrderByDescending(item => item.Sequence))
        {
            try { result.Add(new Segment(path, _activeStartDate, new FileInfo(path).Length)); }
            catch (IOException) { }
        }

        return [.. result];
    }

    private Segment[] CaptureArchivedAndLegacyFiles(DateTime cutoff) =>
    [
        .. EnumerateArchivedRunFiles().Where(file => file.Date >= cutoff)
            .OrderByDescending(file => file.Date).ThenByDescending(file => file.Sequence)
            .Select(ToSegment),
        .. EnumerateDailyFiles(LegacyRuntimePrefix, omitFirstNumber: false).Where(file => file.Date >= cutoff)
            .OrderByDescending(file => file.Date).ThenByDescending(file => file.Sequence)
            .Select(ToSegment)
    ];

    private Segment[] CaptureLegacyRuntimeFiles(DateTime cutoff) =>
    [
        .. EnumerateDailyFiles(LegacyRuntimePrefix, omitFirstNumber: false).Where(file => file.Date >= cutoff)
            .OrderByDescending(file => file.Date).ThenByDescending(file => file.Sequence)
            .Select(ToSegment)
    ];

    private Segment[] CaptureDailyFiles(DailyWriter writer, DateTime cutoff, bool exactDate = false) =>
    [
        .. EnumerateDailyFiles(writer).Where(file => exactDate ? file.Date == cutoff : file.Date >= cutoff)
            .OrderByDescending(file => file.Date).ThenByDescending(file => file.Sequence)
            .Select(ToSegment)
    ];

    private static Segment ToSegment((string Path, DateTime Date, int Sequence) file)
    {
        try { return new Segment(file.Path, file.Date, new FileInfo(file.Path).Length); }
        catch (IOException) { return new Segment(file.Path, file.Date, 0); }
    }

    private static List<StoredEntry> ReadSnapshot(Segment[] files, string source, int tail,
        bool legacyOnly = false, string? dateFilter = null, string? minDate = null)
    {
        if (tail == 0 || files.Length == 0) return [];
        var result = new List<StoredEntry>(Math.Min(tail, 1024));
        var buffer = new byte[8192];
        foreach (var file in files)
        {
            if (file.Length <= 0) continue;
            FileStream stream;
            try
            {
                stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileNotFoundException)
            {
                continue;
            }

            using var owned = stream;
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
                        if (!oversized && TryReadLine(line, source, dateFilter, minDate, out var entry)) result.Add(entry);
                        line.Clear();
                        oversized = false;
                        if (result.Count == tail) return Chronological(result);
                    }
                    else if (!oversized)
                    {
                        if (line.Count < MaxLineBytes) line.Add(buffer[i]);
                        else
                        {
                            line.Clear();
                            oversized = true;
                        }
                    }
            }

            if (!oversized && TryReadLine(line, source, dateFilter, minDate, out var first)) result.Add(first);
            if (result.Count == tail) return Chronological(result);
        }

        return Chronological(result);
    }

    private static bool TryReadLine(List<byte> reversed, string source, string? dateFilter, string? minDate,
        out StoredEntry entry)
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
               (dateFilter is null || entry.Time.StartsWith(dateFilter, StringComparison.Ordinal)) &&
               (minDate is null || string.CompareOrdinal(DateFromTimestamp(entry.Time), minDate) >= 0) &&
               (source.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                source.Equals(entry.Source, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ReadFirstTimestamp(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (var i = 0; i < 8; i++)
            {
                var line = reader.ReadLine();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<StoredEntry>(line, JsonOptions);
                    if (!string.IsNullOrWhiteSpace(entry.Time)) return entry.Time;
                }
                catch (JsonException)
                {
                }
            }
        }
        catch (IOException)
        {
        }

        return null;
    }

    private static string? ReadLastTimestamp(string path)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length <= 0) return null;
            var entries = ReadSnapshot([new Segment(path, DateTime.MinValue, length)], "all", 1);
            return entries.Count > 0 ? entries[^1].Time : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string? DateFromTimestamp(string? time) =>
        time is { Length: >= 10 } ? time[..10] : null;

    private static List<StoredEntry> Chronological(List<StoredEntry> entries)
    {
        entries.Reverse();
        return entries;
    }

    internal void Cleanup()
    {
        var cutoff = _clock.GetLocalNow().Date.AddDays(1 - RetentionDays);

        // Close and remove active run segments only if every entry in them has aged past retention.
        var activePath = Path.Combine(_directory, ActiveFileName);
        if (File.Exists(activePath))
        {
            var lastDateText = DateFromTimestamp(ReadLastTimestamp(activePath));
            if (DateTime.TryParseExact(lastDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var lastDate) && lastDate < cutoff)
            {
                CloseActiveStream();
                TryDelete(activePath);
                foreach (var (overflow, _) in EnumerateActiveOverflowFiles())
                {
                    var overflowLast = DateFromTimestamp(ReadLastTimestamp(overflow));
                    if (DateTime.TryParseExact(overflowLast, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out var overflowDate) && overflowDate < cutoff)
                        TryDelete(overflow);
                }
            }
        }

        // Archived per-run logs: yyyyMMdd-N.jsonl
        foreach (var file in EnumerateArchivedRunFiles())
            if (file.Date < cutoff)
                TryDelete(file.Path);

        // Legacy daily runtime logs: shirobot-yyyyMMdd-NNNNNN.jsonl
        foreach (var file in EnumerateDailyFiles(LegacyRuntimePrefix, omitFirstNumber: false))
            if (file.Date < cutoff)
                TryDelete(file.Path);

        // API login logs: api-login-yyyyMMdd.jsonl
        if (_login.Date < cutoff) _login.Dispose();
        foreach (var file in EnumerateDailyFiles(_login))
            if (file.Date < cutoff)
                TryDelete(file.Path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
    }

    private IEnumerable<(string Path, int Sequence)> EnumerateActiveOverflowFiles()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, ActiveOverflowPrefix + "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(path).AsSpan(ActiveOverflowPrefix.Length);
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var sequence))
                yield return (path, sequence);
        }
    }

    private IEnumerable<(string Path, DateTime Date, int Sequence)> EnumerateArchivedRunFiles()
    {
        foreach (var path in Directory.EnumerateFiles(_directory, "*.jsonl"))
        {
            var fileName = Path.GetFileNameWithoutExtension(path).AsSpan();
            if (TryParseArchivedRunName(fileName, out var date, out var sequence))
                yield return (path, date, sequence);
        }
    }

    private IEnumerable<(string Path, DateTime Date, int Sequence)> EnumerateDailyFiles(DailyWriter writer) =>
        EnumerateDailyFiles(writer.Prefix, writer.OmitFirstNumber);

    private IEnumerable<(string Path, DateTime Date, int Sequence)> EnumerateDailyFiles(string prefix,
        bool omitFirstNumber)
    {
        foreach (var path in Directory.EnumerateFiles(_directory, prefix + "*.jsonl"))
        {
            var name = Path.GetFileNameWithoutExtension(path).AsSpan(prefix.Length);
            var sequence = 0;
            if (name.Length == 15 && name[8] == '-')
            {
                if (!int.TryParse(name[9..], NumberStyles.None, CultureInfo.InvariantCulture, out sequence)) continue;
            }
            else if (!omitFirstNumber || name.Length != 8) continue;

            if (!DateTime.TryParseExact(name[..8], "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var date)) continue;
            yield return (path, date, sequence);
        }
    }
}
