using System.Runtime.Loader;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Startup;

internal sealed class PluginStartup(
    PluginManager plugins,
    HostEventDispatcher events,
    CoreConfig config,
    BotContext bot,
    SharedAssemblyResolver shared)
{
    public void Initialize(string root)
    {
        plugins.PluginRootPath = root;
        try
        {
            bot.AttachRenderer(AvaloniaIntegration.PrepareRenderer(config.AvaloniaTheme));
            shared.Register(["Avalonia", "SkiaSharp", "HarfBuzzSharp", "MicroCom"], AssemblyLoadContext.Default);
            CH.Success("Avalonia 渲染服务已启用。");
        }
        catch (Exception ex)
        {
            CH.Error("Avalonia 渲染服务启动失败: " + ex.Message);
        }
    }

    public void EnableHotReload() => plugins.EnableFileHotReload(events, config.PluginRoutes);

    public void StartLoading()
    {
        var entries = PluginManager.EnumeratePluginEntryAssemblies(plugins.PluginRootPath);
        _ = plugins.ScheduleInitialPluginLoad([.. entries], events, config.PluginRoutes);
    }

    public Task BeginShutdownAsync() => plugins.BeginShutdownAsync();
}
