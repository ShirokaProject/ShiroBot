using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Packages;
using ShiroBot.Plugins.Loading;
using ShiroBot.Plugins.Services;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Core;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Plugins;

internal sealed record PluginProbeInfo(
    string TypeFullName,
    string Id,
    string Name,
    string Version,
    string? Description,
    string? Author,
    PluginCategory Category,
    string? GithubRepo,
    bool IsPluginSingleFile,
    IReadOnlyList<string> SharedAssemblies,
    IReadOnlyList<string> Dependencies,
    int Priority = BotPluginAttribute.DefaultPriority);

/// <summary>How an unload request ended.</summary>
internal enum PluginUnloadOutcome
{
    Unloaded,
    NotLoaded,

    /// <summary>Other loaded plugins depend on it; it keeps running.</summary>
    BlockedByDependents,

    /// <summary>OnUnload threw; the instance was torn down anyway and no longer runs.</summary>
    Failed,

    /// <summary>Its handlers or OnUnload did not finish in time; its code may still be running.</summary>
    TimedOut,
    ShuttingDown
}

internal sealed record PluginProbeCacheEntry(long Length, DateTime LastWriteTimeUtc, PluginProbeInfo? Info);

internal sealed class PluginManager(
    BotContext botContext,
    SharedAssemblyResolver sharedAssemblies,
    ModelPackageRegistry modelPackages,
    HostRuntimeState runtimeState,
    HostLogHub logHub)
{
    private const byte SerializedTypeBoolean = 0x02;
    private const byte SerializedTypeChar = 0x03;
    private const byte SerializedTypeI1 = 0x04;
    private const byte SerializedTypeU1 = 0x05;
    private const byte SerializedTypeI2 = 0x06;
    private const byte SerializedTypeU2 = 0x07;
    private const byte SerializedTypeI4 = 0x08;
    private const byte SerializedTypeU4 = 0x09;
    private const byte SerializedTypeI8 = 0x0A;
    private const byte SerializedTypeU8 = 0x0B;
    private const byte SerializedTypeR4 = 0x0C;
    private const byte SerializedTypeR8 = 0x0D;
    private const byte SerializedTypeString = 0x0E;
    private const byte SerializedTypeType = 0x50;
    private const byte SerializedTypeEnum = 0x55;
    private readonly ConcurrentDictionary<string, byte> _dirtyProbePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LoadedPluginHandle> _loadedPlugins = [];
    private readonly HashSet<string> _loadingPluginIds = new(StringComparer.OrdinalIgnoreCase);

    // Unloads whose collectible assembly stayed referenced, per plugin ID; only a host restart releases them.
    private readonly ConcurrentDictionary<string, int> _retainedAssemblies = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, PluginProbeCacheEntry> _probeCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly PluginServiceRegistry _serviceRegistry = new();

    private readonly ConcurrentDictionary<string, DateTime> _suppressedWatcherPaths =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _watcherReloads =
        new(StringComparer.OrdinalIgnoreCase);

    private HostEventDispatcher? _hotReloadEventDispatcher;
    private PluginRouteConfig? _hotReloadRoutePolicy;
    private bool _isShuttingDown;
    private FileSystemWatcher? _pluginRootWatcher;
    private string? _watchedPluginRoot;

    public string PluginRootPath { get; set; } = string.Empty;

    private Lock PluginLifecycleLock { get; } = new();

    private SemaphoreSlim PluginLifecycleSemaphore { get; } = new(1, 1);

    private SharedAssemblyResolver SharedAssemblies { get; } = sharedAssemblies;

    private ModelPackageRegistry ModelPackages { get; } = modelPackages;

    internal void ValidateInstallCompatibility(string entryPath)
    {
        ContractReferencePreflight.Validate(entryPath, SharedAssemblies);
    }

    internal static IReadOnlyDictionary<string, string> GetContractAbiVersions()
    {
        return AssemblyLoadContext.Default.Assemblies
            .Select(assembly => assembly.GetName())
            .Where(name =>
                name.Name == "ShiroBot.SDK" ||
                name.Name?.StartsWith("ShiroBot.Model.", StringComparison.Ordinal) == true)
            .ToDictionary(name => name.Name!, name => name.Version!.ToString(), StringComparer.OrdinalIgnoreCase);
    }

    public void EnableFileHotReload(HostEventDispatcher eventDispatcher, PluginRouteConfig routePolicy)
    {
        _hotReloadEventDispatcher = eventDispatcher;
        _hotReloadRoutePolicy = routePolicy;
        if (!string.IsNullOrWhiteSpace(PluginRootPath) && Directory.Exists(PluginRootPath))
            EnsurePluginRootWatcher(Path.GetFullPath(PluginRootPath).TrimEnd(Path.DirectorySeparatorChar));
    }

    public static IEnumerable<string> EnumeratePluginEntryAssemblies(string pluginRoot, bool probeMetadata = true)
    {
        var sharedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ShiroBot.SDK.dll"
        };
        var yieldedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A plugin recorded for deletion stays uninstalled even while its files cannot be removed yet.
        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);

        var rootLevelDlls = Directory.EnumerateFiles(pluginRoot, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(dll => !sharedAssemblies.Contains(Path.GetFileName(dll)) &&
                          !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, dll))
            .OrderBy(dll => dll, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var normalizedPath in rootLevelDlls.Select(Path.GetFullPath).Where(yieldedPaths.Add))
            yield return normalizedPath;

        var pluginDirectories = Directory.EnumerateDirectories(pluginRoot)
            .Where(directory => !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, directory))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var directory in pluginDirectories)
        foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                     .Where(path => !sharedAssemblies.Contains(Path.GetFileName(path)))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var normalizedPath = Path.GetFullPath(dll);
            if ((!probeMetadata || TryProbePluginInfo(normalizedPath) is not null) && yieldedPaths.Add(normalizedPath))
                yield return normalizedPath;
        }
    }

    public List<string> GetLoadedPluginNames()
    {
        lock (PluginLifecycleLock)
        {
            return
            [
                .. _loadedPlugins
                    .Select(plugin => plugin.Name)
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            ];
        }
    }

    public async Task<IReadOnlyList<string>> UnloadAllAsync(HostEventDispatcher hostEventDispatcher)
    {
        var names = GetLoadedPluginSnapshot()
            .Select(plugin => plugin.Name)
            .Reverse()
            .ToArray();
        foreach (var name in names) await ScheduleUnloadPluginByName(hostEventDispatcher, name).ConfigureAwait(false);

        return names;
    }

    public async Task ReloadAsync(
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy,
        IReadOnlyList<string> pluginNames)
    {
        foreach (var name in pluginNames.Reverse())
            await ScheduleLoadPluginByName(hostEventDispatcher, routePolicy, name).ConfigureAwait(false);
    }

    public List<string> GetLoadablePluginCandidates(bool includePluginNames = true)
    {
        if (string.IsNullOrWhiteSpace(PluginRootPath) || !Directory.Exists(PluginRootPath))
            return [];

        var pluginRoot = Path.GetFullPath(PluginRootPath).TrimEnd(Path.DirectorySeparatorChar);
        EnsurePluginRootWatcher(pluginRoot);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assemblyPath in EnumerateLoadableCandidateAssemblies(pluginRoot))
        {
            var pluginInfo = TryProbePluginInfoFile(assemblyPath);
            if (pluginInfo is null) continue;
            if (!seenPluginIds.Add(pluginInfo.Id)) continue;

            var parent = Path.GetDirectoryName(assemblyPath);
            if (string.IsNullOrWhiteSpace(parent)) continue;

            var normalizedParent = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar);
            var candidate = string.Equals(normalizedParent, pluginRoot, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(assemblyPath)
                : new DirectoryInfo(normalizedParent).Name;
            var relativeCandidate = Path.GetRelativePath(pluginRoot, assemblyPath)
                .Replace(Path.DirectorySeparatorChar, '/');

            if (!string.IsNullOrWhiteSpace(relativeCandidate) &&
                !relativeCandidate.StartsWith("..", StringComparison.Ordinal)) candidates.Add(relativeCandidate);

            if (!string.IsNullOrWhiteSpace(candidate)) candidates.Add(candidate);

            if (!includePluginNames)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(pluginInfo.Id))
                candidates.Add(pluginInfo.Id);
        }

        return
        [
            .. candidates
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
        ];
    }

    private void EnsurePluginRootWatcher(string pluginRoot)
    {
        if (string.Equals(_watchedPluginRoot, pluginRoot, StringComparison.OrdinalIgnoreCase)) return;

        _pluginRootWatcher?.Dispose();
        _watchedPluginRoot = pluginRoot;
        _pluginRootWatcher = new FileSystemWatcher(pluginRoot)
        {
            Filter = "*",
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size |
                           NotifyFilters.DirectoryName,
            EnableRaisingEvents = true
        };

        // Packages staged for the next start live under .update and must never be loaded live.

        _pluginRootWatcher.Changed += (_, e) =>
        {
            if (!IsStaged(e.FullPath)) SchedulePluginFileReload(e.FullPath);
        };
        _pluginRootWatcher.Created += (_, e) =>
        {
            if (!IsStaged(e.FullPath)) HandleCreatedPluginPath(e.FullPath);
        };
        _pluginRootWatcher.Deleted += (_, e) =>
        {
            if (!IsStaged(e.FullPath)) HandleDeletedPluginPath(e.FullPath);
        };
        _pluginRootWatcher.Renamed += (_, e) =>
        {
            RemoveProbeCache(e.OldFullPath);
            if (!IsStaged(e.FullPath)) HandleCreatedPluginPath(e.FullPath);
        };

        return;

        // Files of a plugin recorded for deletion are leftovers, not something to load or reload.
        bool IsStaged(string path)
        {
            return StagedComponentUpdates.IsStagingPath(pluginRoot, path) ||
                   StagedComponentUpdates.IsPendingDeletion(pluginRoot, path);
        }
    }

    private void MarkProbeDirty(string path)
    {
        if (Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
            _dirtyProbePaths[Path.GetFullPath(path)] = 1;
    }

    private void SchedulePluginFileReload(string path)
    {
        MarkProbeDirty(path);
        if (!Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
            IsWatcherPathSuppressed(path) ||
            _hotReloadEventDispatcher is null ||
            _hotReloadRoutePolicy is null)
            return;

        var fullPath = Path.GetFullPath(path);
        var cancellation = new CancellationTokenSource();
        var previous = _watcherReloads.AddOrUpdate(fullPath, cancellation, (_, old) =>
        {
            old.Cancel();
            old.Dispose();
            return cancellation;
        });
        if (!ReferenceEquals(previous, cancellation)) previous.Dispose();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(750, cancellation.Token).ConfigureAwait(false);
                await WaitForFileReadyAsync(fullPath).ConfigureAwait(false);
                if (!File.Exists(fullPath) || IsWatcherPathSuppressed(fullPath)) return;

                var loaded = GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
                    string.Equals(Path.GetFullPath(plugin.AssemblyPath), fullPath, StringComparison.OrdinalIgnoreCase));
                if (loaded is not null)
                {
                    var source = new FileInfo(fullPath);
                    if (source.Length == loaded.SourceLength &&
                        source.LastWriteTimeUtc == loaded.SourceLastWriteTimeUtc)
                        return; // Coalesced directory notifications must not reload an unchanged DLL.
                    await ScheduleUnloadPluginByName(_hotReloadEventDispatcher, loaded.Name).ConfigureAwait(false);
                    await ScheduleLoadPluginByName(_hotReloadEventDispatcher, _hotReloadRoutePolicy, fullPath)
                        .ConfigureAwait(false);
                    CH.Success($"插件文件热重载成功: {loaded.Name}");
                    return;
                }

                var info = TryProbePluginInfoFile(fullPath);
                if (info is not null)
                {
                    await ScheduleLoadPluginByName(_hotReloadEventDispatcher, _hotReloadRoutePolicy, fullPath)
                        .ConfigureAwait(false);
                    CH.Success($"新插件已自动加载: {info.Name}");
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                CH.Error($"插件文件自动热重载失败: {Path.GetFileName(fullPath)} - {ex.Message}");
            }
            finally
            {
                if (_watcherReloads.TryRemove(fullPath, out var current)) current.Dispose();
            }
        }, cancellationToken: CancellationToken.None);
    }

    private void HandleDeletedPluginPath(string path)
    {
        RemoveProbeCache(path);
        if (_hotReloadEventDispatcher is null) return;

        var fullPath = Path.GetFullPath(path);
        // The host's own replacements and rollbacks also delete the entry DLL for a moment. Such an event can
        // arrive after the plugin is running again; only a file that is really gone means "unload it".
        if (IsWatcherPathSuppressed(fullPath) || File.Exists(fullPath)) return;
        var loaded = GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
            string.Equals(Path.GetFullPath(plugin.AssemblyPath), fullPath, StringComparison.OrdinalIgnoreCase));
        if (loaded is not null) _ = ScheduleUnloadPluginByName(_hotReloadEventDispatcher, loaded.Name);
    }

    private void HandleCreatedPluginPath(string path)
    {
        if (IsWatcherPathSuppressed(path)) return;

        if (Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            HandleCreatedPluginFile(path);
            return;
        }

        _ = Task.Run(async () =>
        {
            var fullPath = Path.GetFullPath(path);
            for (var i = 0; i < 20; i++)
            {
                if (Directory.Exists(fullPath)) break;
                await Task.Delay(200).ConfigureAwait(false);
            }

            if (!Directory.Exists(fullPath)) return;

            foreach (var entryDll in Directory.EnumerateFiles(fullPath, "*.dll", SearchOption.TopDirectoryOnly)
                         .OrderBy(candidate => candidate, StringComparer.OrdinalIgnoreCase))
                if (TryProbePluginInfo(entryDll) is not null)
                    HandleCreatedPluginFile(entryDll);
        });
    }

    private void HandleCreatedPluginFile(string path)
    {
        MarkProbeDirty(path);
        if (!Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)) return;

        _ = Task.Run(async () =>
        {
            var fullPath = Path.GetFullPath(path);
            await WaitForFileReadyAsync(fullPath).ConfigureAwait(false);
            if (IsWatcherPathSuppressed(fullPath)) return;

            var info = TryProbePluginInfoFile(fullPath);
            if (info is null)
            {
                CH.Info($"检测到新 DLL，非插件已忽略: {Path.GetFileName(fullPath)}");
                return;
            }

            CH.Info($"检测到新插件: {info.Name} ({info.Id}) - {fullPath}");
            if (_hotReloadEventDispatcher is not null && _hotReloadRoutePolicy is not null)
                await ScheduleLoadPluginByName(_hotReloadEventDispatcher, _hotReloadRoutePolicy, fullPath)
                    .ConfigureAwait(false);
        });
    }

    private static async Task WaitForFileReadyAsync(string path)
    {
        for (var i = 0; i < 20; i++)
        {
            try
            {
                if (!File.Exists(path)) return;
                await using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 0) return;
            }
            catch (IOException)
            {
                // File is still being copied.
            }
            catch (UnauthorizedAccessException)
            {
                // File is still being copied or locked by another process.
            }

            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    public void SuppressWatcherPath(string path, int seconds = 10)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _suppressedWatcherPaths[NormalizeWatcherPath(path)] = DateTime.UtcNow.AddSeconds(seconds);
    }

    private bool IsWatcherPathSuppressed(string path)
    {
        var now = DateTime.UtcNow;
        var fullPath = NormalizeWatcherPath(path);

        foreach (var (suppressedPath, expiresAt) in _suppressedWatcherPaths.ToArray())
        {
            if (expiresAt <= now)
            {
                _suppressedWatcherPaths.TryRemove(suppressedPath, out _);
                continue;
            }

            if (string.Equals(fullPath, suppressedPath, StringComparison.OrdinalIgnoreCase) ||
                fullPath.StartsWith(suppressedPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string NormalizeWatcherPath(string path)
    {
        return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private void RemoveProbeCache(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!Path.GetExtension(fullPath).Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var directoryPrefix = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                  Path.DirectorySeparatorChar;
            foreach (var cachedPath in _probeCache.Keys
                         .Where(item => item.StartsWith(directoryPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
            {
                _probeCache.TryRemove(cachedPath, out _);
                _dirtyProbePaths.TryRemove(cachedPath, out _);
            }

            return;
        }

        _probeCache.TryRemove(fullPath, out _);
        _dirtyProbePaths.TryRemove(fullPath, out _);
    }

    public List<LoadedPluginHandle> GetLoadedPluginSnapshot()
    {
        lock (PluginLifecycleLock)
        {
            return [.. _loadedPlugins];
        }
    }

    public string? GetPluginLoadError(string pluginId)
    {
        return _loadErrors.GetValueOrDefault(pluginId);
    }


    public async Task<bool> ApplyConfigByIdAsync(string pluginId)
    {
        var plugin = GetLoadedPluginSnapshot().FirstOrDefault(item =>
            string.Equals(item.Name, pluginId, StringComparison.OrdinalIgnoreCase));
        return plugin is not null && await plugin.ApplyCurrentConfigAsync().ConfigureAwait(false);
    }

    private static IEnumerable<string> EnumerateLoadableCandidateAssemblies(string pluginRoot)
    {
        var sharedAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ShiroBot.SDK.dll"
        };
        var yieldedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in EnumeratePluginEntryAssemblies(pluginRoot, false).Where(yieldedPaths.Add))
            yield return entry;

        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        foreach (var directory in Directory.EnumerateDirectories(pluginRoot)
                     .Where(directory => !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, directory))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                     .Where(dll => !sharedAssemblies.Contains(Path.GetFileName(dll)))
                     .OrderBy(dll => dll, StringComparer.OrdinalIgnoreCase)
                     .Select(Path.GetFullPath)
                     .Where(yieldedPaths.Add))
            yield return dll;
    }

    public void BeginShutdown()
    {
        FileSystemWatcher? watcher;
        lock (PluginLifecycleLock)
        {
            _isShuttingDown = true;
            watcher = _pluginRootWatcher;
            _pluginRootWatcher = null;
            _watchedPluginRoot = null;
        }

        watcher?.Dispose();
        foreach (var cancellation in _watcherReloads.Values)
        {
            cancellation.Cancel();
            cancellation.Dispose();
        }

        _watcherReloads.Clear();
    }

    private Task? TryQueuePluginBackgroundTask(Func<Task> taskFactory)
    {
        Task? task;
        lock (PluginLifecycleLock)
        {
            if (_isShuttingDown) return null;

            task = Task.Run(taskFactory);
        }

        return task;
    }

    private Task<T>? TryQueuePluginBackgroundTask<T>(Func<Task<T>> taskFactory)
    {
        lock (PluginLifecycleLock)
        {
            return _isShuttingDown ? null : Task.Run(taskFactory);
        }
    }

    /// <summary>
    ///     Unloads a plugin. The result is false when it could not be unloaded cleanly (dependents still use
    ///     it, OnUnload failed or timed out); an assembly that stays referenced afterwards still counts as
    ///     unloaded, because a replacement loads into a fresh context alongside it.
    /// </summary>
    public async Task<bool> ScheduleUnloadPluginByName(
        HostEventDispatcher hostEventDispatcher,
        string pluginName)
    {
        return await UnloadPluginAsync(hostEventDispatcher, pluginName).ConfigureAwait(false)
            is PluginUnloadOutcome.Unloaded or PluginUnloadOutcome.NotLoaded;
    }

    /// <summary>Names of the loaded plugins that declare a dependency on <paramref name="pluginName" />.</summary>
    public IReadOnlyList<string> GetLoadedDependents(string pluginName)
    {
        lock (PluginLifecycleLock)
        {
            return
            [
                .. _loadedPlugins
                    .Where(plugin => plugin.Dependencies.Contains(pluginName, StringComparer.OrdinalIgnoreCase))
                    .Select(plugin => plugin.Name)
            ];
        }
    }

    /// <summary>Like <see cref="ScheduleUnloadPluginByName" />, but says why a plugin was not unloaded.</summary>
    internal Task<PluginUnloadOutcome> UnloadPluginAsync(
        HostEventDispatcher hostEventDispatcher,
        string pluginName)
    {
        bool shuttingDown;
        lock (PluginLifecycleLock)
        {
            shuttingDown = _isShuttingDown;
        }

        if (shuttingDown)
        {
            CH.Warning($"程序正在退出，忽略热卸载请求: {pluginName}");
            return Task.FromResult(PluginUnloadOutcome.ShuttingDown);
        }

        LoadedPluginHandle? pluginHandle;
        string? blockedPluginName = null;
        string[]? blockingDependents = null;
        lock (PluginLifecycleLock)
        {
            pluginHandle = _loadedPlugins.FirstOrDefault(plugin =>
                string.Equals(plugin.Name, pluginName, StringComparison.OrdinalIgnoreCase));

            if (pluginHandle is not null)
            {
                var dependents = _loadedPlugins
                    .Where(plugin => plugin.Dependencies.Contains(pluginHandle.Name, StringComparer.OrdinalIgnoreCase))
                    .Select(plugin => plugin.Name)
                    .ToArray();
                if (dependents.Length > 0)
                {
                    blockedPluginName = pluginHandle.Name;
                    blockingDependents = dependents;
                    pluginHandle = null;
                }
                else
                {
                    _loadedPlugins.Remove(pluginHandle);
                    hostEventDispatcher.UnregisterPlugin(pluginHandle);
                    runtimeState.SetPluginsCount(_loadedPlugins.Count);
                }
            }
        }

        if (blockingDependents is not null)
        {
            CH.Warning(
                $"无法卸载插件 {blockedPluginName}，以下已加载插件依赖它: " +
                string.Join(", ", blockingDependents));
            return Task.FromResult(PluginUnloadOutcome.BlockedByDependents);
        }

        if (pluginHandle is null)
        {
            CH.Warning($"未找到已加载插件: {pluginName}");
            return Task.FromResult(PluginUnloadOutcome.NotLoaded);
        }

        CH.Info($"已加入热卸载队列: {pluginHandle.Name}");
        var task = TryQueuePluginBackgroundTask(() => ProcessPluginUnloadAsync(pluginHandle));
        if (task is not null)
        {
            return task;
        }

        {
            CH.Warning($"程序正在退出，取消热卸载任务: {pluginHandle.Name}");
            return Task.FromResult(PluginUnloadOutcome.ShuttingDown);
        }
    }

    private async Task<PluginUnloadOutcome> ProcessPluginUnloadAsync(
        LoadedPluginHandle pluginHandle)
    {
        await PluginLifecycleSemaphore.WaitAsync();
        try
        {
            CH.Info($"开始热卸载插件: {pluginHandle.Name}");
            var unloadResult = await pluginHandle.UnloadAsync();

            if (unloadResult.Error is not null)
            {
                CleanupShadowDirectory(unloadResult.ShadowDirectory, unloadResult.Name);
                var restartRequired = unloadResult.Error is TimeoutException
                    ? " 宿主必须重启才能保证插件完全卸载。"
                    : string.Empty;
                var error = $"插件卸载失败: {unloadResult.Name} - {unloadResult.Error.Message}{restartRequired}";
                CH.Error(error);
                runtimeState.RecordEvent(error, "error");
                runtimeState.RecommendRestart("plugin:" + unloadResult.Name,
                    $"插件 {unloadResult.Name} 未完成卸载，建议重启宿主后继续更新。");
                return unloadResult.Error is TimeoutException
                    ? PluginUnloadOutcome.TimedOut
                    : PluginUnloadOutcome.Failed;
            }

            CH.Info($"插件逻辑已卸载，正在后台验证程序集释放: {unloadResult.Name}");

            // Let the unload call stack unwind before forcing collections, otherwise the async state machine
            // that awaited OnUnload may temporarily keep the plugin instance alive.
            await Task.Delay(300);

            var assemblyUnloaded =
                DllLoader<IBotPlugin>.WaitForUnload(unloadResult.AssemblyLoadContextWeakReference);
            CleanupShadowDirectory(unloadResult.ShadowDirectory, unloadResult.Name);
            if (!assemblyUnloaded)
            {
                var aliveObjects = new List<string>();
                if (unloadResult.PluginWeakReference?.IsAlive == true) aliveObjects.Add("plugin");

                if (unloadResult.ContextWeakReference?.IsAlive == true) aliveObjects.Add("plugin-context");

                if (aliveObjects.Count > 0)
                    CH.Warning($"热卸载诊断: {unloadResult.Name} 存活对象: {string.Join(", ", aliveObjects)}");

                _retainedAssemblies.AddOrUpdate(unloadResult.Name, 1, (_, count) => count + 1);
                runtimeState.RecommendRestart("plugin:" + unloadResult.Name,
                    $"插件 {unloadResult.Name} 的旧程序集仍未释放，建议重启宿主完成清理。");
                CH.Warning($"插件逻辑已卸载，但程序集仍有残留引用: {unloadResult.Name} ({unloadResult.AssemblyPath})，建议重启宿主以释放旧程序集。");
                return PluginUnloadOutcome.Unloaded;
            }

            CH.Success($"插件热卸载成功: {unloadResult.Name}");
            runtimeState.RecordEvent($"{unloadResult.Name} 插件已卸载");
            return PluginUnloadOutcome.Unloaded;
        }
        finally
        {
            PluginLifecycleSemaphore.Release();
        }
    }

    private void CleanupShadowDirectory(string? shadowDirectory, string pluginId)
    {
        if (shadowDirectory is null) return;
        try
        {
            if (DeferredShadowCleanup.DeleteOrStage(PluginRootPath, shadowDirectory) is not { } pending) return;
            runtimeState.RecommendRestart("plugin:" + pluginId,
                $"插件 {pluginId} 的旧文件尚未清理，建议重启宿主后完成清理。");
            CH.Warning($"旧插件影子 DLL 清理失败，已登记到 {pending}，建议重启宿主；下次启动将重试清理。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            runtimeState.RecommendRestart("plugin:" + pluginId,
                $"插件 {pluginId} 的旧文件未完成清理，建议重启宿主并检查文件占用。");
            CH.Warning($"旧插件影子 DLL 清理或登记失败: {shadowDirectory} - {ex.Message}，建议重启宿主。");
        }
    }

    /// <summary>How many unloaded versions of the plugin still hold their assembly in this process.</summary>
    internal int GetRetainedAssemblyCount(string pluginId)
    {
        return _retainedAssemblies.GetValueOrDefault(pluginId);
    }

    public Task ScheduleLoadPluginByName(
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy,
        string pluginNameOrPath)
    {
        bool shuttingDown;
        lock (PluginLifecycleLock)
        {
            shuttingDown = _isShuttingDown;
        }

        if (shuttingDown)
        {
            CH.Warning($"程序正在退出，忽略热加载请求: {pluginNameOrPath}");
            return Task.CompletedTask;
        }

        var candidateAssemblies = ResolvePluginLoadCandidates(PluginRootPath, pluginNameOrPath);
        if (candidateAssemblies.Count == 0)
        {
            CH.Warning($"未找到可加载插件: {pluginNameOrPath}");
            return Task.CompletedTask;
        }

        CH.Info($"已加入热加载队列: {pluginNameOrPath}");
        var task = TryQueuePluginBackgroundTask(() => ProcessPluginLoadAsync(
            candidateAssemblies,
            hostEventDispatcher,
            routePolicy));
        if (task is not null)
        {
            return task;
        }

        {
            CH.Warning($"程序正在退出，取消热加载任务: {pluginNameOrPath}");
            return Task.CompletedTask;
        }
    }

    private async Task ProcessPluginLoadAsync(
        IReadOnlyList<string> candidateAssemblies,
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy)
    {
        await PluginLifecycleSemaphore.WaitAsync();
        try
        {
            // An update may preserve file length and ZIP timestamps. Explicit loads
            // must read fresh metadata even while file watcher events are suppressed.
            foreach (var assemblyPath in candidateAssemblies) RemoveProbeCache(assemblyPath);
            await LoadPluginsAsync(
                candidateAssemblies,
                hostEventDispatcher,
                routePolicy);
        }
        finally
        {
            PluginLifecycleSemaphore.Release();
        }
    }

    public Task ScheduleInitialPluginLoad(
        IReadOnlyList<string> pluginDlls,
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy)
    {
        var task = TryQueuePluginBackgroundTask(async () =>
        {
            try
            {
                await ProcessPluginLoadAsync(
                    pluginDlls,
                    hostEventDispatcher,
                    routePolicy).ConfigureAwait(false);
                CH.Success("已加载插件: " + string.Join(", ", GetLoadedPluginNames()));
            }
            catch (Exception ex)
            {
                CH.Error("后台插件加载任务失败: " + ex.Message);
                runtimeState.RecordEvent("后台插件加载任务失败: " + ex.Message, "error");
            }
            finally
            {
                hostEventDispatcher.MarkInitialPluginsReady();
            }
        });

        if (task is not null) return task;

        hostEventDispatcher.MarkInitialPluginsReady();
        return Task.CompletedTask;
    }

    public async Task LoadPluginsAsync(
        IReadOnlyList<string> pluginDlls,
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy,
        bool isInitialBoot = false)
    {
        _ = isInitialBoot; // 保留参数以兼容外部调用约定，已不再使用两阶段加载。
        var orderedPlugins = PrepareSharedContractAssemblies(PreparePluginLoadOrder(pluginDlls));

        foreach (var plugin in orderedPlugins)
            await LoadPluginAsync(plugin.AssemblyPath, hostEventDispatcher, routePolicy, plugin.Info)
                .ConfigureAwait(false);
    }

    private async Task LoadPluginAsync(
        string dll,
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy,
        PluginProbeInfo? preparedPluginInfo = null)
    {
        DllLoader<IBotPlugin>? loader = null;
        IBotPlugin? plugin = null;
        PluginContext? pluginContext = null;
        string? loadingPluginId = null;
        try
        {
            var actualDllPath = Path.GetFullPath(dll);
            if (StagedComponentUpdates.IsPendingDeletion(PluginRootPath, actualDllPath))
            {
                CH.Warning($"插件已登记删除，不再加载: {actualDllPath}");
                return;
            }

            var pluginInfo = preparedPluginInfo ?? ProbePluginInfo(actualDllPath);

            bool alreadyLoadedOrLoading;
            lock (PluginLifecycleLock)
            {
                alreadyLoadedOrLoading = IsPluginLoaded(pluginInfo.Id) || !_loadingPluginIds.Add(pluginInfo.Id);
                if (!alreadyLoadedOrLoading) loadingPluginId = pluginInfo.Id;
            }

            if (alreadyLoadedOrLoading)
            {
                CH.Warning($"插件已加载或正在加载，已跳过：{pluginInfo.Id} ({actualDllPath})");
                return;
            }

            var isRootLevelPluginAssembly = string.Equals(
                Path.GetFullPath(Path.GetDirectoryName(dll) ?? PluginRootPath).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(PluginRootPath).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

            if (isRootLevelPluginAssembly)
                try
                {
                    if (pluginInfo.IsPluginSingleFile)
                    {
                        var pluginDirectory = GetStablePluginDirectory(pluginInfo.Id);
                        var dependencies = await PluginRuntimeDependencyManager.PrepareAsync(
                            actualDllPath).ConfigureAwait(false);
                        ModelPackages.ValidateDependencies(actualDllPath);
                        loader = CreateLoader(dependencies, pluginInfo.Id);
                        plugin = loader.Load(actualDllPath, pluginInfo.TypeFullName);

                        pluginContext = CreatePluginContext(
                            pluginInfo.Id,
                            pluginDirectory);

                        CH.Info($"开始加载插件: {pluginInfo.Name} v{pluginInfo.Version} ");
                        logHub.RegisterSource(
                            pluginInfo.Id,
                            pluginInfo.Description ?? $"{pluginInfo.Name} 日志",
                            pluginInfo.Name,
                            HostLogHub.LogSourceKind.Plugin);

                        using (BotLog.BeginScope(pluginContext.Logger))
                        {
                            await plugin.OnLoad(pluginContext);
                        }

                        var pluginHandle = new LoadedPluginHandle(
                            plugin,
                            pluginContext,
                            loader,
                            actualDllPath,
                            pluginInfo,
                            logHub,
                            CreateGroupRouteFilter(pluginInfo.Id, routePolicy),
                            CreatePriorityOverride(pluginInfo.Id, routePolicy));

                        RegisterLoadedPlugin(pluginHandle, hostEventDispatcher);

                        plugin = null;
                        pluginContext = null;
                        loader = null;
                        CH.Success($"插件加载成功: {pluginInfo.Id} ({actualDllPath})");
                        runtimeState.RecordEvent($"{pluginInfo.Name} 插件已加载");
                        return;
                    }
                    else
                    {
                        //move plugin
                        var pluginDisplayName = pluginInfo.Name;
                        var targetDllRootPath = Path.Combine(PluginRootPath, pluginInfo.Id);
                        var targetDllPath = Path.Combine(targetDllRootPath, $"{pluginInfo.Id}.dll");

                        try
                        {
                            SuppressWatcherPath(targetDllRootPath);
                            SuppressWatcherPath(targetDllPath);
                            Directory.CreateDirectory(targetDllRootPath);
                            File.Copy(actualDllPath, targetDllPath, true);
                            File.Delete(actualDllPath);
                            actualDllPath = targetDllPath;
                        }
                        catch (Exception e)
                        {
                            BotLog.Error($"插件移动/删除出错: {pluginDisplayName} - {e.Message}");
                            runtimeState.RecordEvent($"插件移动/删除出错: {pluginDisplayName} - {e.Message}", "error");
                            throw;
                        }
                    }
                }
                catch (Exception e)
                {
                    _loadErrors[pluginInfo.Id] = e.Message;
                    BotLog.Error(e.Message);
                    runtimeState.RecordEvent(e.Message, "error");
                    await RollbackFailedPluginLoadAsync(
                        pluginInfo.Id,
                        plugin,
                        pluginContext,
                        loader,
                        logHub).ConfigureAwait(false);
                    return;
                }

            if (loader is null)
            {
                // 配置目录使用 dll 实际所在目录；若 dll 直接放在 plugins 根目录，则使用稳定的 plugins/{id} 目录。
                var dllDirectory = Path.GetFullPath(Path.GetDirectoryName(actualDllPath) ?? PluginRootPath)
                    .TrimEnd(Path.DirectorySeparatorChar);
                var normalizedPluginRoot = Path.GetFullPath(PluginRootPath).TrimEnd(Path.DirectorySeparatorChar);
                var pluginDirectory =
                    string.Equals(dllDirectory, normalizedPluginRoot, StringComparison.OrdinalIgnoreCase)
                        ? GetStablePluginDirectory(pluginInfo.Id)
                        : dllDirectory;
                var dependencies = await PluginRuntimeDependencyManager.PrepareAsync(
                    actualDllPath).ConfigureAwait(false);
                ModelPackages.ValidateDependencies(actualDllPath);
                loader = CreateLoader(dependencies, pluginInfo.Id);
                plugin = loader.Load(actualDllPath, pluginInfo.TypeFullName);

                pluginContext = CreatePluginContext(
                    pluginInfo.Id,
                    pluginDirectory);

                CH.Info($"开始加载插件: {pluginInfo.Name} v{pluginInfo.Version} ");
                logHub.RegisterSource(
                    pluginInfo.Id,
                    pluginInfo.Description ?? $"{pluginInfo.Name} 日志",
                    pluginInfo.Name,
                    HostLogHub.LogSourceKind.Plugin);

                using (BotLog.BeginScope(pluginContext.Logger))
                {
                    await plugin.OnLoad(pluginContext);
                }

                var pluginHandle = new LoadedPluginHandle(
                    plugin,
                    pluginContext,
                    loader,
                    actualDllPath,
                    pluginInfo,
                    logHub,
                    CreateGroupRouteFilter(pluginInfo.Id, routePolicy),
                    CreatePriorityOverride(pluginInfo.Id, routePolicy));

                RegisterLoadedPlugin(pluginHandle, hostEventDispatcher);

                plugin = null;
                pluginContext = null;
                loader = null;
                CH.Success($"插件加载成功: {pluginInfo.Id} ({actualDllPath})");
                runtimeState.RecordEvent($"{pluginInfo.Name} 插件已加载");
            }
        }
        catch (Exception ex)
        {
            _loadErrors[loadingPluginId ?? Path.GetFileNameWithoutExtension(dll)] = ex.Message;
            CH.Error($"插件加载失败: {dll} - {ex.Message}");
            runtimeState.RecordEvent($"插件加载失败: {Path.GetFileNameWithoutExtension(dll)} - {ex.Message}", "error");
            await RollbackFailedPluginLoadAsync(
                loadingPluginId ?? Path.GetFileNameWithoutExtension(dll),
                plugin,
                pluginContext,
                loader,
                logHub).ConfigureAwait(false);
        }
        finally
        {
            if (loadingPluginId is not null)
                lock (PluginLifecycleLock)
                {
                    _loadingPluginIds.Remove(loadingPluginId);
                }
        }
    }

    private bool IsPluginLoaded(string pluginId)
    {
        return _loadedPlugins.Any(item => string.Equals(item.Name, pluginId, StringComparison.OrdinalIgnoreCase));
    }

    private void RegisterLoadedPlugin(
        LoadedPluginHandle pluginHandle,
        HostEventDispatcher hostEventDispatcher)
    {
        lock (PluginLifecycleLock)
        {
            _loadedPlugins.Add(pluginHandle);
            _loadErrors.TryRemove(pluginHandle.Name, out _);
            try
            {
                hostEventDispatcher.RegisterPlugin(pluginHandle);
                runtimeState.SetPluginsCount(_loadedPlugins.Count);
            }
            catch
            {
                _loadedPlugins.Remove(pluginHandle);
                hostEventDispatcher.UnregisterPlugin(pluginHandle);
                runtimeState.SetPluginsCount(_loadedPlugins.Count);
                throw;
            }
        }
    }

    private DllLoader<IBotPlugin> CreateLoader(PluginDependencyLayout? dependencies = null, string? pluginId = null)
    {
        return new DllLoader<IBotPlugin>(true, SharedAssemblies, dependencies, true,
            PluginRootPath,
            () => runtimeState.RecommendRestart("plugin:" + pluginId,
                $"插件 {pluginId} 的旧文件尚未清理，建议重启宿主后完成清理。"));
    }

    internal string? ResolveFirstPluginLoadCandidate(string id)
    {
        return ResolvePluginLoadCandidates(PluginRootPath, id) is [var candidate, ..] ? candidate : null;
    }

    private List<PreparedPlugin> PreparePluginLoadOrder(IReadOnlyList<string> pluginDlls)
    {
        var plugins = new Dictionary<string, PreparedPlugin>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in pluginDlls)
        {
            var fullPath = Path.GetFullPath(path);
            var info = TryProbePluginInfoFile(fullPath);
            if (info is null)
            {
                CH.Warning($"DLL 不包含有效插件入口，已跳过: {fullPath}");
                continue;
            }


            if (!plugins.TryAdd(info.Id, new PreparedPlugin(fullPath, info)))
                CH.Warning($"发现重复插件 ID，已跳过: {info.Id} ({fullPath})");
        }

        var ordered = new List<PreparedPlugin>(plugins.Count);
        var states = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var plugin in plugins.Values.OrderBy(plugin => plugin.Info.Id, StringComparer.OrdinalIgnoreCase))
            Visit(plugin, []);

        return ordered;

        bool Visit(PreparedPlugin plugin, List<string> chain)
        {
            if (states.TryGetValue(plugin.Info.Id, out var state))
            {
                switch (state)
                {
                    case 2: return true;
                    case 3: return false;
                    case 1:
                        CH.Error($"检测到插件依赖循环: {string.Join(" -> ", chain.Append(plugin.Info.Id))}");
                        return false;
                }
            }

            states[plugin.Info.Id] = 1;
            chain.Add(plugin.Info.Id);
            var valid = true;
            foreach (var dependencyId in plugin.Info.Dependencies)
            {
                if (plugins.TryGetValue(dependencyId, out var dependency))
                {
                    valid &= Visit(dependency, chain);
                    continue;
                }

                bool dependencyLoaded;
                lock (PluginLifecycleLock)
                {
                    dependencyLoaded = IsPluginLoaded(dependencyId);
                }

                if (dependencyLoaded) continue;
                CH.Error($"插件 {plugin.Info.Id} 缺少依赖插件 {dependencyId}，已跳过加载。");
                valid = false;
            }

            chain.RemoveAt(chain.Count - 1);
            states[plugin.Info.Id] = valid ? 2 : 3;
            if (valid) ordered.Add(plugin);

            return valid;
        }
    }

    private List<PreparedPlugin> PrepareSharedContractAssemblies(IReadOnlyList<PreparedPlugin> plugins)
    {
        var failedPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prepared = new List<PreparedPlugin>(plugins.Count);
        foreach (var plugin in plugins)
        {
            if (plugin.Info.Dependencies.Any(failedPluginIds.Contains))
            {
                failedPluginIds.Add(plugin.Info.Id);
                CH.Error($"插件 {plugin.Info.Id} 的依赖未能准备共享契约，已跳过加载。");
                continue;
            }

            try
            {
                foreach (var assemblyName in plugin.Info.SharedAssemblies)
                {
                    if (SharedAssemblies.TryGetRegisteredAssembly(assemblyName) is not null) continue;

                    var assemblyPath = ResolveSharedContractAssemblyPath(plugin.AssemblyPath, assemblyName)
                                       ?? throw new FileNotFoundException(
                                           $"Shared contract assembly {assemblyName}.dll declared by {plugin.Info.Id} was not found beside the plugin.");
                    SharedAssemblies.RegisterDefaultAssembly(assemblyPath);
                }

                prepared.Add(plugin);
            }
            catch (Exception ex)
            {
                failedPluginIds.Add(plugin.Info.Id);
                CH.Error($"插件 {plugin.Info.Id} 的共享契约准备失败，已跳过加载: {ex.Message}");
            }
        }

        return prepared;
    }

    private string? ResolveSharedContractAssemblyPath(string pluginAssemblyPath, string assemblyName)
    {
        var fileName = assemblyName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? assemblyName
            : assemblyName + ".dll";
        var candidates = new[]
        {
            Path.Combine(Path.GetDirectoryName(pluginAssemblyPath)!, fileName),
            Path.Combine(PluginRootPath, fileName),
            Path.Combine(AppContext.BaseDirectory, fileName)
        };

        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task RollbackFailedPluginLoadAsync(
        string pluginName,
        IBotPlugin? plugin,
        PluginContext? context,
        DllLoader<IBotPlugin>? loader,
        HostLogHub logHub)
    {
        context?.DetachExternalCallbacks();

        if (plugin is not null)
            try
            {
                using (BotLog.BeginScope(new ConsoleLogger($"[Plugin:{pluginName}]", logHub)))
                {
                    if (context is not null) await context.StopLifetimeTasksAsync().ConfigureAwait(false);
                    try
                    {
                        await plugin.OnUnload().ConfigureAwait(false);
                    }
                    finally
                    {
                        if (context is not null) await context.DisposeLifetimeAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex)
            {
                CH.Warning($"回滚插件初始化时清理失败: {pluginName} - {ex.Message}");
            }

        try
        {
            context?.Dispose();
        }
        catch (Exception ex)
        {
            CH.Warning($"回滚插件上下文时清理失败: {pluginName} - {ex.Message}");
        }

        try
        {
            loader?.Unload();
        }
        catch (Exception ex)
        {
            CH.Warning($"回滚插件程序集时清理失败: {pluginName} - {ex.Message}");
        }
    }

    /// <summary>
    ///     仅捕获 plugin 名（string）和 routePolicy 引用，不要让闭包捕获 <see cref="IBotPlugin" />
    ///     实例本身——否则 LoadedPluginHandle 永远握着 plugin 引用，可回收 ALC 卸不掉。
    /// </summary>
    private static Func<string, bool> CreateGroupRouteFilter(string pluginName, PluginRouteConfig routePolicy)
    {
        return groupId => routePolicy.AllowsGroup(pluginName, groupId);
    }

    private static Func<int?> CreatePriorityOverride(string pluginName, PluginRouteConfig routePolicy)
    {
        return () => routePolicy.GetPriority(pluginName);
    }

    private PluginContext CreatePluginContext(
        string pluginName,
        string pluginDirectory)
    {
        return new PluginContext(
            botContext,
            pluginName,
            pluginDirectory,
            logHub,
            _serviceRegistry);
    }

    private string GetStablePluginDirectory(string pluginName)
    {
        return Path.Combine(PluginRootPath, pluginName);
    }

    public IReadOnlyList<string> ResolvePluginLoadCandidates(string pluginRoot, string pluginNameOrPath)
    {
        var candidates = ResolvePluginLoadCandidatesCore(pluginRoot, pluginNameOrPath);
        if (candidates.Count == 0) return candidates;
        // Every way of naming a plugin ends here, so a plugin recorded for deletion cannot be found or loaded.
        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        return pendingDeletion.Count == 0
            ? candidates
            : [.. candidates.Where(path => !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, path))];
    }

    private IReadOnlyList<string> ResolvePluginLoadCandidatesCore(string pluginRoot, string pluginNameOrPath)
    {
        var normalizedInput = pluginNameOrPath.Trim();

        var isDllPath = string.Equals(Path.GetExtension(normalizedInput), ".dll", StringComparison.OrdinalIgnoreCase);
        if (isDllPath || normalizedInput.Contains(Path.DirectorySeparatorChar) ||
            normalizedInput.Contains(Path.AltDirectorySeparatorChar))
        {
            var fullPath = Path.IsPathRooted(normalizedInput)
                ? Path.GetFullPath(normalizedInput)
                : Path.GetFullPath(Path.Combine(HostPaths.Root, normalizedInput));

            if (File.Exists(fullPath)) return [fullPath];

            if (Directory.Exists(fullPath)) return ResolvePluginDirectoryCandidates(fullPath, normalizedInput);

            if (Path.IsPathRooted(normalizedInput))
            {
                return [];
            }

            {
                var pluginRelativePath = Path.GetFullPath(Path.Combine(pluginRoot, normalizedInput));
                if (File.Exists(pluginRelativePath)) return [pluginRelativePath];
                if (Directory.Exists(pluginRelativePath))
                    return ResolvePluginDirectoryCandidates(pluginRelativePath, normalizedInput);
            }

            return [];
        }

        foreach (var alias in GetPluginNameAliases(normalizedInput))
        {
            var directDll = Path.Combine(pluginRoot, $"{alias}.dll");
            if (File.Exists(directDll)) return [Path.GetFullPath(directDll)];

            var pluginDirectoryDll = Path.Combine(pluginRoot, alias, $"{alias}.dll");
            if (File.Exists(pluginDirectoryDll)) return [Path.GetFullPath(pluginDirectoryDll)];

            var pluginDirectory = Path.Combine(pluginRoot, alias);
            if (!Directory.Exists(pluginDirectory)) continue;
            var directoryCandidates = ResolvePluginDirectoryCandidates(pluginDirectory, normalizedInput);
            if (directoryCandidates.Count > 0) return directoryCandidates;
        }

        var inputAliases = GetPluginNameAliases(normalizedInput).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return
        [
            .. EnumerateLoadableCandidateAssemblies(pluginRoot)
                .Where(path =>
                {
                    var fileName = Path.GetFileNameWithoutExtension(path);
                    var directoryName = new DirectoryInfo(Path.GetDirectoryName(path) ?? pluginRoot).Name;
                    var pluginName = TryProbePluginInfoFile(path)?.Id;
                    return NameMatches(fileName, inputAliases) ||
                           (NameMatches(directoryName, inputAliases) &&
                            string.Equals(fileName, directoryName, StringComparison.OrdinalIgnoreCase)) ||
                           NameMatches(pluginName, inputAliases);
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    private List<string> ResolvePluginDirectoryCandidates(string pluginDirectory, string pluginNameOrPath)
    {
        var directoryName = new DirectoryInfo(pluginDirectory).Name;
        var inputName =
            Path.GetFileName(pluginNameOrPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var aliases = GetPluginNameAliases(inputName).Concat(GetPluginNameAliases(directoryName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sameNameDll = Path.Combine(pluginDirectory, $"{directoryName}.dll");
        if (File.Exists(sameNameDll)) return [Path.GetFullPath(sameNameDll)];

        var pluginDlls = Directory.EnumerateFiles(pluginDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(path =>
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (NameMatches(fileName, aliases)) return true;

                var pluginName = TryProbePluginInfoFile(path)?.Id;
                return NameMatches(pluginName, aliases);
            })
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (pluginDlls.Count > 0) return pluginDlls;

        var loadableDlls = Directory.EnumerateFiles(pluginDirectory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(path => TryProbePluginInfoFile(path) is not null)
            .Select(Path.GetFullPath)
            .ToList();

        return loadableDlls.Count == 1 ? loadableDlls : [];
    }

    private static IEnumerable<string> GetPluginNameAliases(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;

        yield return name;

        const string shiroBotPrefix = "ShiroBot.";
        if (name.StartsWith(shiroBotPrefix, StringComparison.OrdinalIgnoreCase) && name.Length > shiroBotPrefix.Length)
            yield return name[shiroBotPrefix.Length..];
    }

    private static bool NameMatches(string? candidate, HashSet<string> aliases)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (aliases.Contains(candidate)) return true;

        return candidate.StartsWith("ShiroBot.", StringComparison.OrdinalIgnoreCase) &&
               aliases.Contains(candidate["ShiroBot.".Length..]);
    }

    private PluginProbeInfo ProbePluginInfo(string assemblyPath)
    {
        return TryProbePluginInfoFile(assemblyPath)
               ?? throw new InvalidOperationException(
                   $"No {nameof(BotPluginAttribute)} found on IBotPlugin type in DLL");
    }

    /// <summary>Probes metadata without loading the assembly; file changes invalidate cached results.</summary>
    internal PluginProbeInfo? TryProbePluginInfoFile(string assemblyPath)
    {
        var fullPath = Path.GetFullPath(assemblyPath);
        if (!File.Exists(fullPath))
        {
            RemoveProbeCache(fullPath);
            return null;
        }

        var fileInfo = new FileInfo(fullPath);
        var dirty = _dirtyProbePaths.ContainsKey(fullPath);
        if (!dirty &&
            _probeCache.TryGetValue(fullPath, out var cached) &&
            cached.Length == fileInfo.Length &&
            cached.LastWriteTimeUtc == fileInfo.LastWriteTimeUtc)
            return cached.Info;

        _dirtyProbePaths.TryRemove(fullPath, out _);
        var info = TryProbePluginInfo(fullPath);
        _probeCache[fullPath] = new PluginProbeCacheEntry(fileInfo.Length, fileInfo.LastWriteTimeUtc, info);
        return info;
    }

    private static PluginProbeInfo? TryProbePluginInfo(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            if (!peReader.HasMetadata) return null;

            var reader = peReader.GetMetadataReader();
            foreach (var typeHandle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(typeHandle);
                var attributes = type.Attributes;
                if ((attributes & TypeAttributes.Interface) != 0 ||
                    (attributes & TypeAttributes.Abstract) != 0) continue;

                RawBotPluginAttribute? pluginAttribute = null;
                foreach (var attributeHandle in type.GetCustomAttributes())
                    if (TryReadBotPluginAttribute(reader, attributeHandle, out var value))
                        pluginAttribute = value;

                // Named attribute fields keep this mapping independent of positional record order.
                // ReSharper disable once UseDeconstruction
                if (pluginAttribute is not { } plugin) continue;
                var id = plugin.Id;
                if (string.IsNullOrWhiteSpace(id)) return null;

                return new PluginProbeInfo(
                    GetTypeDefinitionFullName(reader, type),
                    id,
                    plugin.Name ?? id,
                    plugin.Version ?? "1.0.0",
                    plugin.Description,
                    plugin.Author,
                    plugin.Category ?? PluginCategory.Other,
                    plugin.GithubRepo,
                    plugin.IsPluginSingleFile ?? false,
                    SplitList(plugin.SharedAssemblies),
                    SplitList(plugin.Dependencies),
                    plugin.Priority ?? BotPluginAttribute.DefaultPriority);
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryReadBotPluginAttribute(
        MetadataReader reader,
        CustomAttributeHandle attributeHandle,
        out RawBotPluginAttribute attribute)
    {
        attribute = default;

        var customAttribute = reader.GetCustomAttribute(attributeHandle);
        if (!string.Equals(
                GetAttributeTypeFullName(reader, customAttribute),
                typeof(BotPluginAttribute).FullName,
                StringComparison.Ordinal))
            return false;

        var blob = reader.GetBlobReader(customAttribute.Value);
        if (blob.ReadUInt16() != 1) return false; // CustomAttribute prolog

        var id = blob.ReadSerializedString();
        if (string.IsNullOrWhiteSpace(id)) return false;

        string? name = null;
        string? version = null;
        string? description = null;
        string? author = null;
        PluginCategory? category = null;
        string? githubRepo = null;
        bool? isPluginSingleFile = null;
        string? sharedAssemblies = null;
        string? dependencies = null;
        int? priority = null;

        var namedArgumentCount = blob.ReadUInt16();
        for (var i = 0; i < namedArgumentCount; i++)
        {
            _ = blob.ReadByte(); // FIELD(0x53) or PROPERTY(0x54)
            var typeCode = blob.ReadByte();
            _ = typeCode == SerializedTypeEnum ? blob.ReadSerializedString() : null;
            var memberName = blob.ReadSerializedString();

            switch (memberName)
            {
                case nameof(BotPluginAttribute.Name) when typeCode == SerializedTypeString:
                    name = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Version) when typeCode == SerializedTypeString:
                    version = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Description) when typeCode == SerializedTypeString:
                    description = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Author) when typeCode == SerializedTypeString:
                    author = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Category) when typeCode == SerializedTypeEnum:
                    category = (PluginCategory)blob.ReadInt32();
                    break;
                case nameof(BotPluginAttribute.GithubRepo) when typeCode == SerializedTypeString:
                    githubRepo = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.IsPluginSingleFile) when typeCode == SerializedTypeBoolean:
                    isPluginSingleFile = blob.ReadBoolean();
                    break;
                case nameof(BotPluginAttribute.SharedAssemblies) when typeCode == SerializedTypeString:
                    sharedAssemblies = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Dependencies) when typeCode == SerializedTypeString:
                    dependencies = blob.ReadSerializedString();
                    break;
                case nameof(BotPluginAttribute.Priority) when typeCode == SerializedTypeI4:
                    priority = blob.ReadInt32();
                    break;
                default:
                    if (!TrySkipSerializedFixedArgument(ref blob, typeCode)) return false;
                    break;
            }
        }

        attribute = new RawBotPluginAttribute(
            id,
            name,
            version,
            description,
            author,
            category,
            githubRepo,
            isPluginSingleFile,
            sharedAssemblies,
            dependencies,
            priority);
        return true;
    }

    private static string[] SplitList(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? []
            :
            [
                .. value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
            ];
    }

    private static bool TrySkipSerializedFixedArgument(ref BlobReader blob, byte typeCode)
    {
        try
        {
            switch (typeCode)
            {
                case SerializedTypeBoolean:
                case SerializedTypeI1:
                case SerializedTypeU1:
                    blob.ReadByte();
                    return true;
                case SerializedTypeChar:
                case SerializedTypeI2:
                case SerializedTypeU2:
                    blob.ReadBytes(2);
                    return true;
                case SerializedTypeI4:
                case SerializedTypeU4:
                case SerializedTypeR4:
                    blob.ReadBytes(4);
                    return true;
                case SerializedTypeEnum:
                    blob.ReadInt32();
                    return true;
                case SerializedTypeI8:
                case SerializedTypeU8:
                case SerializedTypeR8:
                    blob.ReadBytes(8);
                    return true;
                case SerializedTypeString:
                case SerializedTypeType:
                    blob.ReadSerializedString();
                    return true;
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    private static string? GetAttributeTypeFullName(MetadataReader reader, CustomAttribute attribute)
    {
        return attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => GetMemberReferenceParentTypeFullName(reader,
                reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor)),
            HandleKind.MethodDefinition => GetTypeDefinitionFullName(reader,
                reader.GetTypeDefinition(reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor)
                    .GetDeclaringType())),
            _ => null
        };
    }

    private static string? GetMemberReferenceParentTypeFullName(MetadataReader reader, MemberReference memberReference)
    {
        return memberReference.Parent.Kind switch
        {
            HandleKind.TypeReference => GetTypeReferenceFullName(reader,
                reader.GetTypeReference((TypeReferenceHandle)memberReference.Parent)),
            HandleKind.TypeDefinition => GetTypeDefinitionFullName(reader,
                reader.GetTypeDefinition((TypeDefinitionHandle)memberReference.Parent)),
            _ => null
        };
    }

    private static string GetTypeDefinitionFullName(MetadataReader reader, TypeDefinition type)
    {
        var name = reader.GetString(type.Name);
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private static string GetTypeReferenceFullName(MetadataReader reader, TypeReference type)
    {
        var name = reader.GetString(type.Name);
        var ns = reader.GetString(type.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    private readonly record struct RawBotPluginAttribute(
        string Id,
        string? Name,
        string? Version,
        string? Description,
        string? Author,
        PluginCategory? Category,
        string? GithubRepo,
        bool? IsPluginSingleFile,
        string? SharedAssemblies,
        string? Dependencies,
        int? Priority);


    private sealed record PreparedPlugin(string AssemblyPath, PluginProbeInfo Info);
}