using ShiroBot.Components.Reloading;

namespace ShiroBot.Plugins.Loading;

/// <summary>Watch directory moves as well as DLL changes. Policy and file access belong to the coordinator.</summary>
internal sealed class PluginDirectoryWatcher(string root, Action<DirectoryChange> emit) : IDisposable
{
    private readonly FileSystemWatcher _watcher = DirectoryChange.Watch(root, "*", true, emit);

    public string Root => _watcher.Path;

    public void Dispose() => _watcher.Dispose();
}
