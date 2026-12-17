using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Dashboard;
using ShiroBot.Plugins.Loading;
using ShiroBot.Plugins.Services;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Dashboard;

namespace ShiroBot.Adapters;

/// <summary>Owns one running instance and releases its host references before checking assembly collection.</summary>
internal sealed class AdapterRuntime(
    string id, string configPath, string name, string assemblyPath,
    IBotAdapter adapter, DllLoader<IBotAdapter> loader, BotAdapterAttribute metadata,
    IAsyncDisposable eventSubscription, IDisposable? configWatch, IConfigurableAdapter? configurable,
    object? currentConfig, string shadowAssemblyPath, BotContext botContext, HostLogHub logs, HostRuntimeState runtimeState)
{
    private static readonly ConditionalWeakTable<IBotAdapter, DashboardOwner> Dashboards = new();

    public string Id { get; } = id;
    public string ConfigPath { get; } = configPath;
    public string Name { get; } = name;
    public string AssemblyPath { get; } = assemblyPath;
    public BotAdapterAttribute Metadata { get; } = metadata;
    public IBotAdapter? Adapter { get; private set; } = adapter;
    private DllLoader<IBotAdapter>? Loader { get; set; } = loader;
    private IAsyncDisposable? EventSubscription { get; set; } = eventSubscription;
    private IDisposable? ConfigWatch { get; set; } = configWatch;
    private IConfigurableAdapter? Configurable { get; set; } = configurable;
    private object? CurrentConfig { get; set; } = currentConfig;
    public string ShadowAssemblyPath { get; } = shadowAssemblyPath;
    public string ShadowRoot { get; } = Path.GetDirectoryName(shadowAssemblyPath)!;
    public Lazy<byte[]> SourceHash { get; } = new(() => FileChangeQueue.Fingerprint(shadowAssemblyPath));
    public IDashboardOwner? Dashboard => Adapter is { } current && Dashboards.TryGetValue(current, out var owner)
        ? owner : null;

    public async Task<bool> ApplyCurrentConfigAsync()
    {
        if (Configurable is null || Adapter is null) return false;
        var candidate = ConfigContext.LoadUntyped(Adapter.Config, Configurable.ConfigType);
        await ApplyConfigAsync(candidate).ConfigureAwait(false);
        return true;
    }

    public async Task ApplyConfigAsync(object candidate)
    {
        if (Configurable is { } config && Adapter is { } current)
            CurrentConfig = await ApplyConfigAsync(current, config, CurrentConfig, candidate).ConfigureAwait(false);
    }

    public async Task StopAsync(bool waitForAssemblyRelease = true, bool force = false)
    {
        // The resource-holding frame must return before testing ALC collection under Runtime Async.
        var pending = await BeginUnloadAsync(force).ConfigureAwait(false);
        if (pending.StopError is { } stopError)
            throw new ComponentUnloadPendingException(
                $"Adapter {Metadata.Name} 的 StopAsync 未能完成（{stopError}），已强制移除；它的代码可能仍在运行，重启宿主后才能完全卸载。");
        if (!waitForAssemblyRelease)
        {
            Record("info", "adapter stopped for process exit; assembly collection will be left to process teardown");
            runtimeState.RecordEvent($"{Metadata.Name} Adapter stopped");
            return;
        }

        Record("info", "collectible AssemblyLoadContext.Unload requested; waiting for collection");
        await Task.Delay(200).ConfigureAwait(false);
        if (!DllLoader<IBotAdapter>.WaitForUnload(pending.AlcReference))
        {
            var survivors = pending.References.GetAliveReferences();
            Record("error", $"Adapter ALC unload timed out after {pending.Started.ElapsedMilliseconds} ms; " +
                            $"alc_alive={pending.AlcReference?.IsAlive == true}; surviving_refs=[{string.Join(", ", survivors)}]; " +
                            $"assembly={AssemblyPath}");
            var holder = survivors.Count > 0 ? $"仍存活的宿主侧引用: {string.Join(", ", survivors)}"
                : "宿主侧没有发现残留引用，引用可能由组件自身持有（静态字段、计时器、未释放的连接等）";
            throw new ComponentUnloadPendingException(
                $"Adapter {Metadata.Name} 已停止，但程序集仍被引用，重启宿主后才能完成卸载。{holder}。");
        }

        Record("info", $"Adapter ALC collected successfully after {pending.Started.ElapsedMilliseconds} ms");
        runtimeState.RecordEvent($"{Metadata.Name} Adapter unloaded");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<UnloadPending> BeginUnloadAsync(bool force)
    {
        var current = Adapter ?? throw new InvalidOperationException($"Adapter {Metadata.Name} 已进入卸载状态。");
        var subscription = EventSubscription ?? throw new InvalidOperationException($"Adapter {Metadata.Name} 已进入卸载状态。");
        var currentLoader = Loader ?? throw new InvalidOperationException($"Adapter {Metadata.Name} 已进入卸载状态。");
        var references = new UnloadReferences(new WeakReference(current), new WeakReference(subscription),
            ConfigWatch is null ? null : new WeakReference(ConfigWatch),
            Configurable is null ? null : new WeakReference(Configurable),
            CurrentConfig is null ? null : new WeakReference(CurrentConfig));
        var started = Stopwatch.StartNew();
        string? stopError = null;
        Record("info", $"unload begin; assembly={AssemblyPath}; adapter_ref={RuntimeHelpers.GetHashCode(current)}; " +
                       $"subscription_ref={RuntimeHelpers.GetHashCode(subscription)}");
        try
        {
            using (BotLog.BeginScope(current.Logger))
                await StopAsync(current).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Record("error", $"unload aborted in StopAsync after {started.ElapsedMilliseconds} ms: {ex}");
            if (!force) throw;
            stopError = ex is TimeoutException ? "超时" : ex.Message;
            await ReleaseFailedStopAsync(current).ConfigureAwait(false);
        }

        if (stopError is null) Record("info", $"StopAsync completed in {started.ElapsedMilliseconds} ms");
        try
        {
            ConfigWatch?.Dispose();
            Record("info", "config watcher disposed");
            var drained = subscription.DisposeAsync().AsTask();
            await (force ? drained.WaitAsync(TimeSpan.FromSeconds(10)) : drained).ConfigureAwait(false);
            Record("info", $"event subscription drained in {started.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            Record("error", $"unload cleanup failed after {started.ElapsedMilliseconds} ms: {ex}");
            if (!force) throw;
            stopError ??= ex is TimeoutException ? "事件订阅清理超时" : ex.Message;
        }

        botContext.UnregisterAdapter(current);
        Record("info", "adapter removed from BotContext");
        ReleaseRuntimeReferences();
        Record("info", "adapter runtime references cleared");
        return new UnloadPending(references, currentLoader.BeginUnload(), started, stopError);
    }

    public void ReleaseRuntimeReferences()
    {
        Adapter = null;
        Loader = null;
        EventSubscription = null;
        // Even a disposed watcher can retain the component's closed generic configuration type.
        ConfigWatch = null;
        Configurable = null;
        CurrentConfig = null;
    }

    private void Record(string level, string message) => logs.Record("system", level, $"Adapter lifecycle [{Id}]: {message}");

    internal static async Task<object?> ApplyConfigAsync(IBotAdapter adapter, IConfigurableAdapter configurable,
        object? current, object candidate)
    {
        if (Fingerprint(candidate, configurable.ConfigType) == Fingerprint(current, configurable.ConfigType)) return current;
        if (configurable.ApplyMode == ConfigApplyMode.RestartComponent)
        {
            await StopAsync(adapter).ConfigureAwait(false);
            try
            {
                await configurable.ApplyConfigAsync(candidate).ConfigureAwait(false);
                await StartAsync(adapter).ConfigureAwait(false);
            }
            catch
            {
                if (current is not null)
                {
                    await configurable.ApplyConfigAsync(current).ConfigureAwait(false);
                    await StartAsync(adapter).ConfigureAwait(false);
                }
                throw;
            }
        }
        else
        {
            await configurable.ApplyConfigAsync(candidate).ConfigureAwait(false);
        }
        return candidate;
    }

    internal static Task StartAsync(IBotAdapter adapter)
    {
        if (adapter is ILifetimeAwareAdapter aware)
        {
            var lifetime = new PluginLifetimeScope();
            aware.Lifetime = lifetime;
            RegisterDashboard(adapter, lifetime);
        }
        return adapter.StartAsync();
    }

    internal static async Task StopAsync(IBotAdapter adapter)
    {
        var scope = (adapter as ILifetimeAwareAdapter)?.Lifetime as PluginLifetimeScope;
        scope?.Cancel();
        await adapter.StopAsync().ConfigureAwait(false);
        if (scope is null) return;
        await scope.StopTasksAsync().ConfigureAwait(false);
        await scope.DisposeResourcesAsync().ConfigureAwait(false);
        Dashboards.Remove(adapter);
    }

    private static async Task ReleaseFailedStopAsync(IBotAdapter adapter)
    {
        try
        {
            if ((adapter as ILifetimeAwareAdapter)?.Lifetime is PluginLifetimeScope scope)
                await scope.DisposeResourcesAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            BotLog.Warning($"强制移除 Adapter 时释放资源失败: {ex.Message}");
        }
        Dashboards.Remove(adapter);
    }

    private static string Fingerprint(object? config, Type configType)
    {
        try
        {
            return JsonSerializer.Serialize(ConfigFingerprintValue.Create(config));
        }
        catch
        {
            return RuntimeHelpers.GetHashCode(config ?? configType).ToString(CultureInfo.InvariantCulture);
        }
    }

    private static void RegisterDashboard(IBotAdapter adapter, PluginLifetimeScope lifetime)
    {
        if (adapter.GetExtension<Action<IPluginDashboard>>() is not { } register) return;
        var dashboard = new PluginDashboardScope(async work =>
        {
            if (lifetime.Stopping.IsCancellationRequested) return false;
            try
            {
                await lifetime.Run(_ => work()).ConfigureAwait(false);
                return true;
            }
            catch (ObjectDisposedException) when (lifetime.Stopping.IsCancellationRequested)
            {
                return false;
            }
        }, lifetime);
        Dashboards.Remove(adapter);
        Dashboards.Add(adapter, new DashboardOwner(adapter.GetType().Name, dashboard));
        register(dashboard);
    }

    private sealed record DashboardOwner(string Name, PluginDashboardScope? Dashboard) : IDashboardOwner;
    private sealed record UnloadPending(UnloadReferences References, WeakReference? AlcReference, Stopwatch Started,
        string? StopError);
    private sealed record UnloadReferences(WeakReference Adapter, WeakReference Subscription, WeakReference? ConfigWatch,
        WeakReference? Configurable, WeakReference? CurrentConfig)
    {
        public List<string> GetAliveReferences()
        {
            var alive = new List<string>();
            if (Adapter.IsAlive) alive.Add("adapter-instance");
            if (Subscription.IsAlive) alive.Add("event-subscription");
            if (ConfigWatch?.IsAlive == true) alive.Add("config-watch");
            if (Configurable?.IsAlive == true) alive.Add("configurable-interface");
            if (CurrentConfig?.IsAlive == true) alive.Add("config-object");
            return alive;
        }
    }
}
