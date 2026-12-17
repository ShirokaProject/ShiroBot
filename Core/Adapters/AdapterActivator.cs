using System.Reflection;
using ShiroBot.Adapters.Compatibility;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Packages;
using ShiroBot.Plugins.Loading;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;

namespace ShiroBot.Adapters;

/// <summary>Creates a runtime from a private assembly snapshot; cleans up when activation fails.</summary>
internal sealed class AdapterActivator(string adapterRoot, SharedAssemblyResolver sharedAssemblies,
    ModelPackageRegistry modelPackages, BotContext botContext, AdapterEventBridge eventBridge,
    HostRuntimeState runtimeState, HostLogHub logHub)
{
    public async Task<AdapterRuntime> ActivateAsync(string adapterPath, string? expectedId,
        string? logicalAssemblyPath, string? instanceId, string? configPath, string? instanceName,
        Action<string> validateInstance, Func<string, object, Task> configChanged)
    {
        Trace("begin");
        if (!File.Exists(adapterPath)) throw new FileNotFoundException("Adapter DLL 不存在。", adapterPath);
        Trace("metadata");
        var probe = AdapterContractProbe.ReadMetadata(adapterPath)
                    ?? throw new InvalidOperationException($"Adapter 未声明有效的 {nameof(BotAdapterAttribute)}。");
        if (!string.IsNullOrWhiteSpace(expectedId) && !expectedId.Equals(probe.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Adapter ID 不匹配: 期望 {expectedId}，实际 {probe.Id}。");
        instanceId ??= probe.Id;
        validateInstance(instanceId);

        foreach (var contract in probe.SharedAssemblies)
        {
            if (modelPackages.ContainsAssembly(contract)) continue;
            var path = Path.Combine(Path.GetDirectoryName(adapterPath) ?? adapterRoot, contract + ".dll");
            if (!File.Exists(path)) throw new FileNotFoundException($"Adapter 声明的共享程序集 {contract}.dll 不存在。", path);
            sharedAssemblies.RegisterDefaultAssembly(path);
        }

        Trace("dependencies");
        modelPackages.ValidateDependencies(adapterPath);
        var dependencies = await PluginRuntimeDependencyManager.PrepareAsync(adapterPath).ConfigureAwait(false);
        Trace("shadow copy");
        var loadPath = CreateShadow(adapterPath);
        var loader = new DllLoader<IBotAdapter>(true, sharedAssemblies, dependencies);
        IAsyncDisposable? subscription = null;
        IDisposable? configWatch = null;
        IBotAdapter? adapter = null;
        var registered = false;
        try
        {
            Trace("DLL activation");
            adapter = loader.Load(loadPath, probe.TypeFullName);
            var metadata = adapter.GetType().GetCustomAttribute<BotAdapterAttribute>(false)
                           ?? throw new InvalidOperationException($"Adapter 未声明 {nameof(BotAdapterAttribute)}。");
            configPath ??= Path.Combine(Path.GetDirectoryName(logicalAssemblyPath ?? adapterPath) ?? adapterRoot, "config.toml");
            adapter.Config = ConfigContext.ForAdapter(configPath, instanceId);
            adapter.Logger = new ConsoleLogger($"[Adapter:{instanceId}]", logHub);
            var configurable = adapter as IConfigurableAdapter;
            object? initialConfig = null;
            if (configurable is not null)
            {
                Trace("initial config");
                initialConfig = await configurable.InitializeConfigAsync(adapter.Config).ConfigureAwait(false);
            }

            Trace("instance registration");
            botContext.RegisterAdapter(adapter, instanceId, instanceName ?? metadata.Name);
            registered = true;
            subscription = eventBridge.Bridge(instanceId, adapter.Platform, adapter.Event);
            Trace("start");
            using (BotLog.BeginScope(adapter.Logger))
                await AdapterRuntime.StartAsync(adapter).ConfigureAwait(false);
            if (configurable is not null)
            {
                Trace("watch config");
                configWatch = ConfigContext.WatchUntyped(adapter.Config, configurable.ConfigType,
                    updated => _ = configChanged(instanceId, updated));
            }

            var runtime = new AdapterRuntime(instanceId, configPath, instanceName ?? metadata.Name,
                Path.GetFullPath(logicalAssemblyPath ?? adapterPath), adapter, loader, metadata, subscription,
                configWatch, configurable, initialConfig, loadPath, botContext, logHub, runtimeState);
            Trace("log registration");
            logHub.RegisterSource(instanceId, metadata.Name,
                string.IsNullOrWhiteSpace(instanceName) ? instanceId : instanceName, HostLogHub.LogSourceKind.Adapter);
            runtimeState.RecordEvent($"{metadata.Name} Adapter loaded");
            return runtime;
        }
        catch
        {
            if (subscription is not null) await subscription.DisposeAsync().ConfigureAwait(false);
            configWatch?.Dispose();
            if (registered && adapter is not null) botContext.UnregisterAdapter(adapter);
            if (adapter is not null)
            {
                try
                {
                    await AdapterRuntime.StopAsync(adapter).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    BotLog.Warning($"清理启动失败的 Adapter {instanceId} 时停止失败: {ex.Message}");
                }
            }
            loader.Unload();
            AdapterPackageFiles.TryDeleteDirectory(Path.GetDirectoryName(loadPath));
            throw;
        }

        void Trace(string stage)
        {
            if (Environment.GetEnvironmentVariable("SHIROBOT_LIFECYCLE_DIAGNOSTICS") == "true")
                Console.WriteLine($"Adapter load probe: {stage}: {adapterPath}");
        }
    }

    private static string CreateShadow(string assemblyPath)
    {
        var sourceRoot = Path.GetDirectoryName(assemblyPath) ?? throw new InvalidOperationException("无法创建 Adapter 重载快照。");
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot", "adapter-reload", Guid.NewGuid().ToString("N"));
        try
        {
            foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                if (!ReloadShadow.IsLoadFile(source)) continue;
                var target = Path.Combine(root, Path.GetRelativePath(sourceRoot, source));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(source, target);
            }
            return Path.Combine(root, Path.GetRelativePath(sourceRoot, assemblyPath));
        }
        catch
        {
            AdapterPackageFiles.TryDeleteDirectory(root);
            throw;
        }
    }
}
