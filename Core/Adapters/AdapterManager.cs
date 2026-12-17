using System.Reflection;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Packages;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using static ShiroBot.Adapters.AdapterPackageFiles;

namespace ShiroBot.Adapters;

/// <summary>Serializes runtime changes and coordinates instance replacement, rollback and host status.</summary>
internal sealed partial class AdapterManager(
    string adapterRoot, SharedAssemblyResolver sharedAssemblies, ModelPackageRegistry modelPackages,
    BotContext botContext, AdapterEventBridge eventBridge, HostRuntimeState runtimeState, HostLogHub logHub)
{
    private readonly Dictionary<string, AdapterRuntime> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _errors = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _restartRequiredErrors = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _sync = new();
    private readonly AdapterActivator _activator = new(adapterRoot, sharedAssemblies, modelPackages,
        botContext, eventBridge, runtimeState, logHub);

    public bool IsLoaded
    {
        get
        {
            lock (_sync) return _entries.Count > 0;
        }
    }

    public IReadOnlyList<string> AssemblyPaths =>
        [.. Snapshot().Select(entry => entry.AssemblyPath).Distinct(StringComparer.OrdinalIgnoreCase)];

    public IReadOnlyList<string> LoadedIds
    {
        get
        {
            lock (_sync) return [.. _entries.Keys];
        }
    }

    public Task<bool> ApplyConfigByIdAsync(string id) => WithGateAsync(async () =>
    {
        var entry = Find(id);
        return entry is not null && await entry.ApplyCurrentConfigAsync().ConfigureAwait(false);
    });

    public Assembly? GetLoadedAssembly(string id)
    {
        lock (_sync) return _entries.GetValueOrDefault(id)?.Adapter?.GetType().Assembly;
    }

    internal IDashboardOwner? GetDashboardOwner(string id)
    {
        lock (_sync) return _entries.GetValueOrDefault(id)?.Dashboard;
    }

    public void ForgetRemovedAdapter(string id)
    {
        lock (_sync)
        {
            if (_entries.ContainsKey(id)) throw new InvalidOperationException("无法清理仍在运行的 Adapter 状态。");
            _errors.Remove(id);
            _restartRequiredErrors.Remove(id);
        }
    }

    public IReadOnlyList<AdapterRuntimeSnapshot> GetSnapshot()
    {
        lock (_sync)
        {
            return
            [
                .. _entries.Values.Where(entry => entry.Adapter is not null).Select(entry => new AdapterRuntimeSnapshot(
                    entry.Id, entry.Name, entry.Metadata.Version, entry.Adapter!.Platform, entry.Metadata.Description,
                    entry.AssemblyPath, true, null, false)),
                .. _errors.Where(error => !_entries.ContainsKey(error.Key)).Select(error => new AdapterRuntimeSnapshot(
                    error.Key, error.Key, null, null, null, null, false, error.Value, _restartRequiredErrors.Contains(error.Key)))
            ];
        }
    }

    public object CreateStatus()
    {
        var entries = Snapshot();
        var primary = entries.FirstOrDefault();
        return new
        {
            loaded = entries.Length > 0,
            id = primary?.Id,
            name = primary?.Name,
            version = primary?.Metadata.Version,
            platform = primary?.Adapter?.Platform,
            assembly_path = primary?.AssemblyPath,
            adapters = entries.Select(entry => new
            {
                id = entry.Id, name = entry.Name, version = entry.Metadata.Version,
                platform = entry.Adapter?.Platform, assembly_path = entry.AssemblyPath
            }).ToArray()
        };
    }

    public Task LoadAsync(IEnumerable<string> assemblyPaths) => WithGateAsync(async () =>
    {
        foreach (var path in assemblyPaths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Snapshot(path).Length > 0) continue;
            try
            {
                await LoadCoreAsync(path).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                RecordError(Path.GetFileNameWithoutExtension(path), ex);
                logHub.Record("system", "error", $"Adapter 加载失败: {Path.GetFileName(path)} - {ex.Message}");
                runtimeState.RecordEvent($"Adapter load failed: {Path.GetFileName(path)} - {ex.Message}", "error");
            }
        }
        UpdateRuntimeState();
    });

    public Task LoadByIdAsync(string id, string assemblyPath) => LoadOneAsync(assemblyPath, id);

    public Task LoadInstanceAsync(InstalledAdapterInstance instance) => WithGateAsync(async () =>
    {
        if (Find(instance.Id) is not null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(instance.ConfigPath)!);
            await LoadInstanceCoreAsync(instance).ConfigureAwait(false);
            UpdateRuntimeState();
        }
        catch (Exception ex)
        {
            RecordError(instance.Id, ex);
            throw;
        }
    });

    public Task LoadOneAsync(string assemblyPath, string? expectedId = null) => WithGateAsync(async () =>
    {
        if (!string.IsNullOrWhiteSpace(expectedId) && Find(expectedId) is not null) return;
        try
        {
            await LoadCoreAsync(Path.GetFullPath(assemblyPath), expectedId).ConfigureAwait(false);
            UpdateRuntimeState();
        }
        catch (Exception ex)
        {
            RecordError(expectedId ?? Path.GetFileNameWithoutExtension(assemblyPath), ex);
            throw;
        }
    });

    /// <summary>Materializing a shared config restarts the implicit instance inside the same lifecycle lock.</summary>
    public Task<InstalledAdapterInstance> CreateInstanceAsync(AdapterPackageManager packages, string packageId,
        string id, string? name) => WithGateAsync(async () =>
    {
        var implicitRunning = packages.ListInstances().FirstOrDefault(item => item.Implicit &&
            item.PackageId.Equals(packageId, StringComparison.OrdinalIgnoreCase) && Find(item.Id) is not null);
        if (implicitRunning is not null && Find(implicitRunning.Id) is { } running)
        {
            await StopAndRemoveAsync(running).ConfigureAwait(false);
            UpdateRuntimeState();
        }
        try
        {
            return packages.CreateInstance(packageId, id, name);
        }
        finally
        {
            if (implicitRunning is not null && packages.GetInstance(implicitRunning.Id) is { } restarted)
            {
                try
                {
                    await LoadInstanceCoreAsync(restarted).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    RecordError(restarted.Id, ex);
                    throw;
                }
                finally
                {
                    UpdateRuntimeState();
                }
            }
        }
    });

    public Task ReloadByIdAsync(string id) => WithGateAsync(async () =>
    {
        var entry = Find(id) ?? throw new InvalidOperationException($"未加载 Adapter: {id}");
        await ReloadEntryAsync(entry).ConfigureAwait(false);
        UpdateRuntimeState();
    });

    /// <param name="id">Instance to stop.</param>
    /// <param name="force">Remove failed or timed out instances and require a restart before loading a replacement.</param>
    public Task StopByIdAsync(string id, bool force = false) => WithGateAsync(async () =>
    {
        if (Find(id) is not { } entry) return;
        try
        {
            await StopAndRemoveAsync(entry, force: force).ConfigureAwait(false);
        }
        finally
        {
            UpdateRuntimeState();
        }
    });

    public Task<bool> ReloadChangedAsync(string assemblyPath, CancellationToken token = default) => WithGateAsync(async () =>
    {
        var path = Path.GetFullPath(assemblyPath);
        var entries = Snapshot(path);
        if (entries.Length == 0 || !File.Exists(path) || new FileInfo(path).Length == 0 ||
            StagedComponentUpdates.IsStagingPath(adapterRoot, path) ||
            StagedComponentUpdates.IsPendingDeletion(adapterRoot, path)) return false;
        var installed = FileChangeQueue.Fingerprint(path);
        var changed = entries.Where(entry => !entry.SourceHash.Value.AsSpan().SequenceEqual(installed)).ToArray();
        if (changed.Length == 0) return false;
        token.ThrowIfCancellationRequested();
        var succeeded = true;
        foreach (var entry in changed) succeeded &= await ReloadEntryAsync(entry).ConfigureAwait(false);
        UpdateRuntimeState();
        return succeeded;
    }, token);

    public Task ReloadAsync(string? assemblyPath = null) => WithGateAsync(async () =>
    {
        var paths = assemblyPath is null ? AssemblyPaths.ToArray() : [Path.GetFullPath(assemblyPath)];
        if (paths.Length == 0 && assemblyPath is null)
            throw new InvalidOperationException("当前未加载 Adapter，必须提供 assemblyPath。");
        foreach (var path in paths)
        {
            var entries = Snapshot(path);
            if (entries.Length == 0) await LoadCoreAsync(path).ConfigureAwait(false);
            else
                foreach (var entry in entries)
                    await ReloadEntryAsync(entry).ConfigureAwait(false);
        }
        UpdateRuntimeState();
    });

    public Task StopAsync(string? assemblyPath = null) => StopCoreAsync(assemblyPath, true);

    /// <summary>Stops connections at process exit without waiting for collectible assemblies.</summary>
    public Task StopForShutdownAsync() => StopCoreAsync(null, false);

    private Task StopCoreAsync(string? assemblyPath, bool waitForAssemblyRelease) => WithGateAsync(async () =>
    {
        foreach (var entry in Snapshot(assemblyPath is null ? null : Path.GetFullPath(assemblyPath)))
            await StopAndRemoveAsync(entry, waitForAssemblyRelease).ConfigureAwait(false);
        UpdateRuntimeState();
    });

    private async Task<bool> ReloadEntryAsync(AdapterRuntime entry)
    {
        var shadowPath = entry.ShadowAssemblyPath;
        try
        {
            await StopEntryAsync(entry).ConfigureAwait(false);
        }
        finally
        {
            RemoveStopped(entry);
        }
        try
        {
            await LoadCoreAsync(entry.AssemblyPath, entry.Metadata.Id, instanceId: entry.Id,
                configPath: entry.ConfigPath, instanceName: entry.Name).ConfigureAwait(false);
            return true;
        }
        catch (Exception reloadError)
        {
            try
            {
                await LoadCoreAsync(shadowPath, entry.Metadata.Id, entry.AssemblyPath, entry.Id, entry.ConfigPath,
                    entry.Name).ConfigureAwait(false);
                RecordError(entry.Id, new InvalidOperationException(
                    $"Adapter reload failed; restored shadow copy: {reloadError.Message}"));
                return false;
            }
            catch (Exception restoreError)
            {
                RecordError(entry.Id, new InvalidOperationException(
                    $"Adapter reload and shadow restore failed: {reloadError.Message}; {restoreError.Message}"));
                throw new InvalidOperationException($"Adapter {entry.Metadata.Name} 重载失败且旧版本恢复失败。",
                    new AggregateException(reloadError, restoreError));
            }
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("SHIROBOT_LIFECYCLE_DIAGNOSTICS") == "true")
                Console.WriteLine($"Adapter reload probe: deleting old shadow {entry.ShadowRoot}");
            TryDeleteDirectory(entry.ShadowRoot);
            if (Environment.GetEnvironmentVariable("SHIROBOT_LIFECYCLE_DIAGNOSTICS") == "true")
                Console.WriteLine("Adapter reload probe: old shadow deleted");
        }
    }

    private async Task StopAndRemoveAsync(AdapterRuntime entry, bool waitForAssemblyRelease = true, bool force = false)
    {
        try
        {
            await StopEntryAsync(entry, waitForAssemblyRelease, force).ConfigureAwait(false);
            if (waitForAssemblyRelease) TryDeleteDirectory(entry.ShadowRoot);
        }
        catch (Exception ex) when (force && ex is not ComponentUnloadPendingException)
        {
            logHub.Record("system", "error", $"Adapter lifecycle [{entry.Id}]: forced removal after unload failure: {ex}");
            entry.ReleaseRuntimeReferences();
            var error = new ComponentUnloadPendingException(
                $"Adapter {entry.Metadata.Name} 卸载时出错（{ex.Message}），已强制移除；重启宿主后才能完全卸载。");
            RecordError(entry.Id, error);
            throw error;
        }
        finally
        {
            RemoveStopped(entry);
        }
    }

    private async Task StopEntryAsync(AdapterRuntime entry, bool waitForAssemblyRelease = true, bool force = false)
    {
        try
        {
            await entry.StopAsync(waitForAssemblyRelease, force).ConfigureAwait(false);
        }
        catch (ComponentUnloadPendingException ex)
        {
            RecordError(entry.Id, ex);
            throw;
        }
    }

    private Task LoadInstanceCoreAsync(InstalledAdapterInstance instance) => LoadCoreAsync(instance.AssemblyPath,
        instance.PackageId, instanceId: instance.Id, configPath: instance.ConfigPath, instanceName: instance.Name);

    private async Task LoadCoreAsync(string adapterPath, string? expectedId = null, string? logicalAssemblyPath = null,
        string? instanceId = null, string? configPath = null, string? instanceName = null)
    {
        if (StagedComponentUpdates.IsPendingDeletion(adapterRoot, logicalAssemblyPath ?? adapterPath))
            throw new InvalidOperationException("该适配器已登记删除，不再加载；重启宿主完成删除后可重新安装。");
        var entry = await _activator.ActivateAsync(adapterPath, expectedId, logicalAssemblyPath, instanceId,
            configPath, instanceName, ValidateNewInstance, QueueConfigUpdateAsync).ConfigureAwait(false);
        lock (_sync)
        {
            _entries.Add(entry.Id, entry);
            _errors.Remove(entry.Id);
            _restartRequiredErrors.Remove(entry.Id);
        }
    }

    private void ValidateNewInstance(string id)
    {
        lock (_sync)
        {
            if (_restartRequiredErrors.Contains(id))
                throw new ComponentUnloadPendingException($"Adapter 实例 {id} 的旧程序集尚未释放，请重启宿主后再启动或替换。");
            if (_entries.ContainsKey(id)) throw new InvalidOperationException($"适配器实例 {id} 已加载，不能重复加载。");
        }
    }

    private async Task QueueConfigUpdateAsync(string id, object candidate)
    {
        try
        {
            await WithGateAsync(async () =>
            {
                if (Find(id) is { } entry) await entry.ApplyConfigAsync(candidate).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logHub.Record("system", "error", $"Adapter 配置热重载失败: {id} - {ex.Message}");
            runtimeState.RecordEvent($"Adapter config reload failed: {id} - {ex.Message}", "error");
        }
    }

    // Preserve the existing service entry points for callers that exercise individual adapter lifecycles.
    internal static Task<object?> ApplyAdapterConfigAsync(IBotAdapter adapter, IConfigurableAdapter configurable,
        object? current, object candidate) => AdapterRuntime.ApplyConfigAsync(adapter, configurable, current, candidate);

    internal static Task StartAdapterAsync(IBotAdapter adapter) => AdapterRuntime.StartAsync(adapter);

    internal static Task StopAdapterAsync(IBotAdapter adapter) => AdapterRuntime.StopAsync(adapter);

    private AdapterRuntime? Find(string id)
    {
        lock (_sync) return _entries.GetValueOrDefault(id);
    }

    private AdapterRuntime[] Snapshot(string? path = null)
    {
        lock (_sync)
        {
            return [.. _entries.Values.Where(entry => path is null ||
                entry.AssemblyPath.Equals(path, StringComparison.OrdinalIgnoreCase))];
        }
    }

    private void RemoveStopped(AdapterRuntime entry)
    {
        if (entry.Adapter is not null) return;
        lock (_sync) _entries.Remove(entry.Id);
    }

    private void UpdateRuntimeState()
    {
        var names = Snapshot().Select(entry => entry.Metadata.Name).ToArray();
        runtimeState.SetAdapter(names.Length == 0 ? "none" : string.Join(", ", names),
            names.Length == 0 ? "not_loaded" : "connected");
    }

    private void RecordError(string id, Exception exception)
    {
        lock (_sync)
        {
            _errors[id] = exception.Message;
            if (exception is ComponentUnloadPendingException) _restartRequiredErrors.Add(id);
        }
        if (exception is ComponentUnloadPendingException)
            runtimeState.RecommendRestart("adapter:" + id, $"适配器 {id} 的旧程序集仍未释放，建议重启宿主完成清理。");
    }

    private Task WithGateAsync(Func<Task> action) => WithGateAsync(async () =>
    {
        await action().ConfigureAwait(false);
        return true;
    });

    private async Task<T> WithGateAsync<T>(Func<Task<T>> action, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}

internal sealed record AdapterRuntimeSnapshot(string Id, string Name, string? Version, string? Platform,
    string? Description, string? AssemblyPath, bool Loaded, string? Error, bool RestartRequired);
