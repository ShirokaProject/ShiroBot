using System.Security.Cryptography;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Components.Reloading;

/// <summary>Each path gets its own quiet period. Shutdown cancels pending work and drains running callbacks.</summary>
internal sealed class FileChangeQueue
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopped;
    private int _running;

    public void Schedule(string path, Func<string, CancellationToken, Task> process)
    {
        lock (_gate)
        {
            if (_stopped) return;
            if (_pending.Remove(path, out var old)) old.Cancel();
            var current = new CancellationTokenSource();
            _pending.Add(path, current);
            _running++;
            _ = RunAsync(path, current, process);
        }
    }

    private async Task RunAsync(string path, CancellationTokenSource current,
        Func<string, CancellationToken, Task> process)
    {
        try
        {
            await Task.Delay(750, current.Token).ConfigureAwait(false);
            await process(path, current.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested) { }
        catch (Exception ex)
        {
            BotLog.Error($"处理文件变更失败: {path} - {ex.Message}");
        }
        finally
        {
            lock (_gate)
            {
                if (_pending.TryGetValue(path, out var entry) && ReferenceEquals(entry, current))
                    _pending.Remove(path);
                current.Dispose();
                if (--_running == 0 && _stopped) _drained.TrySetResult();
            }
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            foreach (var item in _pending.Values.ToArray()) item.Cancel();
            if (_running == 0) _drained.TrySetResult();
            return _drained.Task;
        }
    }

    // A locked or still-changing DLL is not a deletion. Require two matching, readable samples.
    public static async Task<bool> WaitForFileAsync(string path, CancellationToken token)
    {
        (long Length, DateTime Modified)? previous = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var sample = (stream.Length, File.GetLastWriteTimeUtc(path));
                if (stream.Length > 0 && previous == sample) return true;
                previous = sample;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                previous = null;
            }

            await Task.Delay(150, token).ConfigureAwait(false);
        }

        throw new IOException("文件仍被占用或写入尚未完成，已跳过此次重载。");
    }

    public static byte[] Fingerprint(string path)
    {
        using var stream = File.OpenRead(path);
        return SHA256.HashData(stream);
    }
}
