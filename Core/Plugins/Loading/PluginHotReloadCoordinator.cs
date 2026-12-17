using System.Collections.Concurrent;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Plugins.Loading;

internal enum PluginChangeKind { Load, Reload, Unload }

internal readonly record struct PluginChange(PluginChangeKind Kind, string Path, string Id);

/// <summary>Coalesce filesystem notifications and reconcile the installed files with the running plugins.</summary>
internal sealed class PluginHotReloadCoordinator(PluginManager plugins, PluginDiscovery discovery)
{
    private readonly Lock _gate = new();
    private readonly FileChangeQueue _queue = new();
    private readonly ConcurrentDictionary<string, DateTime> _suppressed = new(StringComparer.OrdinalIgnoreCase);
    private PluginDirectoryWatcher? _watcher;
    private volatile Func<string, CancellationToken, Task>? _apply;
    private bool _stopped;

    // Candidate listing also watches the directory for cache invalidation, without enabling automatic loads.
    public void Watch(string root, Func<string, CancellationToken, Task>? apply = null)
    {
        lock (_gate)
        {
            if (_stopped) return;
            if (apply is not null) _apply = apply;
            if (string.Equals(_watcher?.Root, root, StringComparison.OrdinalIgnoreCase)) return;
            _watcher?.Dispose();
            _watcher = new PluginDirectoryWatcher(root, change => OnChange(root, change));
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _watcher?.Dispose();
            _watcher = null;
        }

        return _queue.StopAsync();
    }

    public void Suppress(string path, int seconds)
    {
        if (!string.IsNullOrWhiteSpace(path))
            _suppressed[Path.TrimEndingDirectorySeparator(Path.GetFullPath(path))] = DateTime.UtcNow.AddSeconds(seconds);
    }

    private bool IsSuppressed(string path)
    {
        var now = DateTime.UtcNow;
        foreach (var entry in _suppressed)
        {
            if (entry.Value <= now)
                _suppressed.TryRemove(entry);
            else if (path.Equals(entry.Key, StringComparison.OrdinalIgnoreCase) || IsUnder(path, entry.Key))
                return true;
        }

        return false;
    }

    private static bool IsUnder(string path, string directory) =>
        path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private void OnChange(string root, DirectoryChange change)
    {
        if (change.Kind == DirectoryChangeKind.Rescan)
        {
            CH.Warning($"插件目录监听异常，重新检查插件: {root} - {change.Error?.Message}");
            discovery.Invalidate(root);
            if (_apply is not null) _queue.Schedule(root, RescanAsync);
            return;
        }

        if (change.OldPath is { } old) QueuePath(old);
        QueuePath(change.Path);
        return;

        void QueuePath(string path)
        {
            if (StagedComponentUpdates.IsStagingPath(root, path)) return;
            if (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                discovery.Invalidate(path);
                if (_apply is not null && !IsSuppressed(path)) _queue.Schedule(path, ReconcileAsync);
                return;
            }

            // Moving an entire plugin directory need not produce notifications for its children.
            if (change.Kind == DirectoryChangeKind.Changed ||
                !string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(path).Equals(StagedComponentUpdates.DirectoryName, StringComparison.OrdinalIgnoreCase))
                return;

            discovery.Invalidate(path);
            if (_apply is not null && !IsSuppressed(path)) _queue.Schedule(path, RescanAsync);
        }
    }

    private Task RescanAsync(string directory, CancellationToken token)
    {
        if (IsSuppressed(directory)) return Task.CompletedTask;
        var paths = plugins.GetLoadedPluginSnapshot().Select(plugin => plugin.AssemblyPath)
            .Where(path => IsUnder(path, directory)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(directory))
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plugins.PluginRootPath));
            paths.UnionWith(directory.Equals(root, StringComparison.OrdinalIgnoreCase)
                ? PluginDiscovery.EnumerateEntries(root, probeMetadata: false)
                : Directory.EnumerateFiles(directory, "*.dll"));
        }

        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (!IsSuppressed(path)) _queue.Schedule(path, ReconcileAsync);
        }

        return Task.CompletedTask;
    }

    private async Task ReconcileAsync(string path, CancellationToken token)
    {
        if (ShouldIgnore(path)) return;
        await FileChangeQueue.WaitForFileAsync(path, token).ConfigureAwait(false);
        if (_apply is { } apply) await apply(path, token).ConfigureAwait(false);
    }

    private bool ShouldIgnore(string path) =>
        IsSuppressed(path) || StagedComponentUpdates.IsStagingPath(plugins.PluginRootPath, path) ||
        StagedComponentUpdates.IsPendingDeletion(plugins.PluginRootPath, path);

    // Called under the lifecycle semaphore. Another operation may have installed or removed the plugin while waiting.
    public PluginChange? GetChange(string path)
    {
        if (ShouldIgnore(path)) return null;
        var loaded = plugins.GetLoadedPluginSnapshot();
        var previous = loaded.FirstOrDefault(item => item.AssemblyPath.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (!File.Exists(path))
            return previous is null ? null : new(PluginChangeKind.Unload, path, previous.Name);

        if (previous is not null && previous.SourceHash.Value.AsSpan().SequenceEqual(FileChangeQueue.Fingerprint(path)))
            return null;

        var info = PluginMetadataReader.TryRead(path);
        if (info is null) return null; // An incomplete or invalid replacement must not evict a working instance.
        if (previous is not null) return new(PluginChangeKind.Reload, path, previous.Name);

        var sameId = loaded.FirstOrDefault(item => item.Name.Equals(info.Id, StringComparison.OrdinalIgnoreCase));
        if (sameId is null) return new(PluginChangeKind.Load, path, info.Id);
        // The new side of a rename may settle before the old side.
        return File.Exists(sameId.AssemblyPath) || ShouldIgnore(sameId.AssemblyPath)
            ? null
            : new(PluginChangeKind.Reload, path, sameId.Name);
    }
}
