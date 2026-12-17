namespace ShiroBot.Components.Reloading;

internal enum DirectoryChangeKind { Created, Changed, Deleted, Renamed, Rescan }

internal readonly record struct DirectoryChange(DirectoryChangeKind Kind, string Path, string? OldPath = null,
    Exception? Error = null)
{
    public static FileSystemWatcher Watch(string directory, string filter, bool recursive, Action<DirectoryChange> emit)
    {
        var watcher = new FileSystemWatcher(directory, filter)
        {
            IncludeSubdirectories = recursive,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size |
                           (recursive ? NotifyFilters.DirectoryName : 0)
        };
        watcher.Created += (_, e) => emit(new(DirectoryChangeKind.Created, e.FullPath));
        watcher.Changed += (_, e) => emit(new(DirectoryChangeKind.Changed, e.FullPath));
        watcher.Deleted += (_, e) => emit(new(DirectoryChangeKind.Deleted, e.FullPath));
        watcher.Renamed += (_, e) => emit(new(DirectoryChangeKind.Renamed, e.FullPath, e.OldFullPath));
        watcher.Error += (_, e) => emit(new(DirectoryChangeKind.Rescan, directory, Error: e.GetException()));
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }
}
