namespace ShiroBot.Configuration;

/// <summary>
/// A reentrant lock shared by all host writers of one file. Drop idle entries, including temporary adapter paths.
/// This scope is synchronous and must be disposed on the thread that acquired it.
/// </summary>
internal sealed class ConfigFileLock : IDisposable
{
    private static readonly Dictionary<string, ConfigFileLock> Active = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock Registry = new();
    private readonly Lock _gate = new();
    private readonly string _path;
    private int _users;

    private ConfigFileLock(string path) => _path = path;

    public static ConfigFileLock Acquire(string path)
    {
        var fullPath = Path.GetFullPath(path);
        ConfigFileLock entry;
        lock (Registry)
        {
            if (!Active.TryGetValue(fullPath, out entry!))
                Active.Add(fullPath, entry = new ConfigFileLock(fullPath));
            entry._users++;
        }

        // Count waiters before leaving the registry, but never block other paths while waiting.
        entry._gate.Enter();
        return entry;
    }

    public void Dispose()
    {
        _gate.Exit();
        lock (Registry)
        {
            if (--_users == 0) Active.Remove(_path);
        }
    }
}
