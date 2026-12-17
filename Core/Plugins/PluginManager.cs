using System.Collections.Concurrent;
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
    private readonly ConcurrentDictionary<string, string> _loadErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<LoadedPluginHandle> _loadedPlugins = [];

    // Unloads whose collectible assembly stayed referenced, per plugin ID; only a host restart releases them.
    private readonly ConcurrentDictionary<string, int> _retainedAssemblies = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<string, PluginProbeCacheEntry> _probeCache =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly PluginServiceRegistry _serviceRegistry = new();

    private PluginHotReloadCoordinator? _hotReload;
    private volatile bool _isShuttingDown;

    private PluginHotReloadCoordinator HotReload
    {
        get
        {
            lock (PluginLifecycleLock) return _hotReload ??= new PluginHotReloadCoordinator(this);
        }
    }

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
        if (!Directory.Exists(PluginRootPath)) return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(PluginRootPath));
        HotReload.Watch(root, (path, token) => ApplyFileChangeAsync(path, eventDispatcher, routePolicy, token));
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
            .Where(directory => !Path.GetFileName(directory).Equals(StagedComponentUpdates.DirectoryName,
                                    StringComparison.OrdinalIgnoreCase) &&
                                !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, directory))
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
            if ((!probeMetadata || PluginMetadataReader.TryRead(normalizedPath) is not null) && yieldedPaths.Add(normalizedPath))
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
        HotReload.Watch(pluginRoot);
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenPluginIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var assemblyPath in EnumeratePluginEntryAssemblies(pluginRoot, probeMetadata: false))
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

    public void SuppressWatcherPath(string path, int seconds = 10) => HotReload.Suppress(path, seconds);

    internal void RemoveProbeCache(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            _probeCache.TryRemove(fullPath, out _);
            return;
        }

        var prefix = Path.TrimEndingDirectorySeparator(fullPath) + Path.DirectorySeparatorChar;
        foreach (var key in _probeCache.Keys)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                _probeCache.TryRemove(key, out _);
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

    public Task BeginShutdownAsync()
    {
        _isShuttingDown = true;
        return HotReload.StopAsync();
    }

    // Only entry points acquire this semaphore. Core methods can compose unload + load without releasing it.
    private async Task<T> WithLifecycleAsync<T>(Func<Task<T>> action, CancellationToken token = default)
    {
        await PluginLifecycleSemaphore.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }
        finally
        {
            PluginLifecycleSemaphore.Release();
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
        return Task.Run(() => WithLifecycleAsync(() => UnloadPluginCoreAsync(hostEventDispatcher, pluginName)));
    }

    private async Task<PluginUnloadOutcome> UnloadPluginCoreAsync(HostEventDispatcher hostEventDispatcher,
        string pluginName)
    {
        if (_isShuttingDown) return PluginUnloadOutcome.ShuttingDown;

        var pluginHandle = GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
            string.Equals(plugin.Name, pluginName, StringComparison.OrdinalIgnoreCase));
        if (pluginHandle is null)
        {
            CH.Warning($"未找到已加载插件: {pluginName}");
            return PluginUnloadOutcome.NotLoaded;
        }

        var dependents = GetLoadedDependents(pluginName);
        if (dependents.Count > 0)
        {
            CH.Warning($"无法卸载插件 {pluginName}，以下已加载插件依赖它: {string.Join(", ", dependents)}");
            return PluginUnloadOutcome.BlockedByDependents;
        }

        lock (PluginLifecycleLock)
        {
            _loadedPlugins.Remove(pluginHandle);
            hostEventDispatcher.UnregisterPlugin(pluginHandle);
            runtimeState.SetPluginsCount(_loadedPlugins.Count);
        }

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
        if (_isShuttingDown) return Task.CompletedTask;
        var candidates = ResolvePluginLoadCandidates(PluginRootPath, pluginNameOrPath);
        if (candidates.Count == 0)
        {
            CH.Warning($"未找到可加载插件: {pluginNameOrPath}");
            return Task.CompletedTask;
        }

        CH.Info($"已加入热加载队列: {pluginNameOrPath}");
        return Task.Run(() => LoadPluginBatchAsync(candidates, hostEventDispatcher, routePolicy));
    }

    public Task ScheduleInitialPluginLoad(
        IReadOnlyList<string> pluginDlls,
        HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy)
    {
        return Task.Run(async () =>
        {
            try
            {
                await LoadPluginBatchAsync(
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
    }

    private Task ApplyFileChangeAsync(string path, HostEventDispatcher dispatcher, PluginRouteConfig routes,
        CancellationToken token)
    {
        return WithLifecycleAsync(async () =>
        {
            if (_isShuttingDown || HotReload.GetChange(path) is not { } change) return false;
            token.ThrowIfCancellationRequested();
            if (change.Kind != PluginChangeKind.Load)
            {
                var outcome = await UnloadPluginCoreAsync(dispatcher, change.Id).ConfigureAwait(false);
                if (outcome != PluginUnloadOutcome.Unloaded || change.Kind == PluginChangeKind.Unload) return false;
            }

            if (_isShuttingDown || token.IsCancellationRequested) return false;
            if (!await LoadPluginBatchCoreAsync([change.Path], dispatcher, routes).ConfigureAwait(false)) return false;
            CH.Success(change.Kind == PluginChangeKind.Reload
                ? $"插件文件热重载成功: {change.Id}"
                : $"新插件已自动加载: {change.Id}");
            return true;
        }, token);
    }

    internal Task<bool> LoadPluginBatchAsync(IReadOnlyList<string> pluginDlls, HostEventDispatcher dispatcher,
        PluginRouteConfig routes) =>
        WithLifecycleAsync(() => LoadPluginBatchCoreAsync(pluginDlls, dispatcher, routes));

    private async Task<bool> LoadPluginBatchCoreAsync(IReadOnlyList<string> pluginDlls,
        HostEventDispatcher dispatcher, PluginRouteConfig routes)
    {
        if (_isShuttingDown) return false;
        // An update can preserve both the file length and the ZIP timestamp, even with the watcher suppressed.
        foreach (var path in pluginDlls) RemoveProbeCache(path);
        var ordered = PrepareSharedContractAssemblies(PreparePluginLoadOrder(pluginDlls));
        var loaded = false;
        foreach (var plugin in ordered)
        {
            if (_isShuttingDown) break;
            loaded |= await ActivatePluginAsync(plugin, dispatcher, routes).ConfigureAwait(false);
        }

        return loaded;
    }

    private async Task<bool> ActivatePluginAsync(PreparedPlugin prepared, HostEventDispatcher hostEventDispatcher,
        PluginRouteConfig routePolicy)
    {
        var (actualDllPath, pluginInfo) = prepared;
        if (StagedComponentUpdates.IsStagingPath(PluginRootPath, actualDllPath) ||
            StagedComponentUpdates.IsPendingDeletion(PluginRootPath, actualDllPath))
            return false;

        if (IsPluginLoaded(pluginInfo.Id))
        {
            CH.Warning($"插件已加载，已跳过: {pluginInfo.Id} ({actualDllPath})");
            return false;
        }

        DllLoader<IBotPlugin>? loader = null;
        IBotPlugin? plugin = null;
        PluginContext? pluginContext = null;
        try
        {
            var pluginDirectory = Path.GetDirectoryName(actualDllPath)!;
            if (pluginDirectory.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(PluginRootPath)),
                    StringComparison.OrdinalIgnoreCase))
            {
                // Loose single-file plugins only use the stable directory for configuration.
                pluginDirectory = GetStablePluginDirectory(pluginInfo.Id);
                if (!pluginInfo.IsPluginSingleFile)
                {
                    var target = Path.Combine(pluginDirectory, $"{pluginInfo.Id}.dll");
                    SuppressWatcherPath(pluginDirectory);
                    Directory.CreateDirectory(pluginDirectory);
                    File.Copy(actualDllPath, target, true);
                    File.Delete(actualDllPath);
                    actualDllPath = target;
                }
            }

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
            return true;
        }
        catch (Exception ex)
        {
            _loadErrors[pluginInfo.Id] = ex.Message;
            CH.Error($"插件加载失败: {actualDllPath} - {ex.Message}");
            runtimeState.RecordEvent($"插件加载失败: {pluginInfo.Id} - {ex.Message}", "error");
            await RollbackFailedPluginLoadAsync(pluginInfo.Id, plugin, pluginContext, loader, logHub)
                .ConfigureAwait(false);
            return false;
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
            .. EnumeratePluginEntryAssemblies(pluginRoot, probeMetadata: false)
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
        if (_probeCache.TryGetValue(fullPath, out var cached) &&
            cached.Length == fileInfo.Length &&
            cached.LastWriteTimeUtc == fileInfo.LastWriteTimeUtc)
            return cached.Info;

        var info = PluginMetadataReader.TryRead(fullPath);
        _probeCache[fullPath] = new PluginProbeCacheEntry(fileInfo.Length, fileInfo.LastWriteTimeUtc, info);
        return info;
    }

    private sealed record PreparedPlugin(string AssemblyPath, PluginProbeInfo Info);
}