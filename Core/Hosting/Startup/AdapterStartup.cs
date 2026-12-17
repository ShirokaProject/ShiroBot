using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Abstractions;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Startup;

internal sealed class AdapterStartup(
    AdapterManager adapters,
    AdapterPackageManager packages,
    ComponentReloadCoordinator coordinator,
    HostRuntimeState runtime)
{
    public ComponentFileWatcher WatchFiles(string[] paths) => new(paths, coordinator);

    public Task StopAsync() => adapters.StopForShutdownAsync();

    public Task LoadAsync(string[] paths, Task shutdownRequested)
    {
        CH.Info("宿主服务已就绪，开始逐个加载适配器...");
        return coordinator.ExecuteAdapterMutationAsync(async () =>
        {
            var instances = packages.ListInstances().Where(instance => instance.Active).ToArray();
            if (paths.Length == 0 && instances.Length == 0)
            {
                runtime.SetAdapter("none", "not_loaded");
                runtime.RecordEvent("以无 adapter 模式启动");
                return;
            }

            // Installed packages load through their active instances, never again as loose DLLs.
            var installed = packages.List().Select(package => package.AssemblyPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths.Where(path => !installed.Contains(path)))
            {
                if (shutdownRequested.IsCompleted) break;
                await adapters.LoadAsync([path]).ConfigureAwait(false);
            }

            foreach (var instance in instances)
            {
                if (shutdownRequested.IsCompleted) break;
                try
                {
                    await adapters.LoadInstanceAsync(instance).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    BotLog.Error($"Adapter 实例 {instance.Id} 加载失败: {ex.Message}");
                }
            }

            CH.Success($"已加载 {adapters.LoadedIds.Count} 个 Adapter。 ");
        });
    }
}
