using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Components.Reloading;

/// <summary>Watch only the adapter entry points selected by startup. An overflow never discovers new adapters.</summary>
internal sealed class ComponentFileWatcher : IAsyncDisposable
{
    private readonly FileChangeQueue _queue = new();
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly ComponentReloadCoordinator _coordinator;

    public ComponentFileWatcher(IEnumerable<string> adapterPaths, ComponentReloadCoordinator coordinator)
    {
        _coordinator = coordinator;
        try
        {
            foreach (var group in adapterPaths.Select(Path.GetFullPath)
                         .GroupBy(path => Path.GetDirectoryName(path)!, StringComparer.OrdinalIgnoreCase))
            {
                var paths = group.ToHashSet(StringComparer.OrdinalIgnoreCase);
                _watchers.Add(DirectoryChange.Watch(group.Key, "*.dll", false, change => OnChange(change, paths)));
            }
        }
        catch
        {
            foreach (var watcher in _watchers) watcher.Dispose();
            _ = _queue.StopAsync();
            throw;
        }
    }

    private void OnChange(DirectoryChange change, HashSet<string> paths)
    {
        if (change.Kind == DirectoryChangeKind.Rescan)
        {
            BotLog.Warning($"适配器目录监听异常，重新检查在用 DLL: {change.Path} - {change.Error?.Message}");
            foreach (var path in paths) _queue.Schedule(path, ReloadAsync);
            return;
        }

        if (paths.Contains(change.Path)) _queue.Schedule(change.Path, ReloadAsync);
        if (change.OldPath is { } old && paths.Contains(old)) _queue.Schedule(old, ReloadAsync);
    }

    private async Task ReloadAsync(string path, CancellationToken token)
    {
        if (!await FileChangeQueue.WaitForFileAsync(path, token).ConfigureAwait(false)) return;
        if (await _coordinator.ReloadChangedAdapterAsync(path, token).ConfigureAwait(false))
            BotLog.Info($"检测到 Adapter 文件变化，热重载完成: {Path.GetFileName(path)}");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var watcher in _watchers) watcher.Dispose();
        await _queue.StopAsync().ConfigureAwait(false);
    }
}
