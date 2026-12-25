using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShiroBot.Components.Reloading;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Commands;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Migration;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.Metadata;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;
using HostOptions = ShiroBot.Hosting.Startup.HostOptions;

namespace ShiroBot.Hosting;

internal sealed class ShiroBotHost(HostLifetime lifetime, HostLogHub logs) : IAsyncDisposable
{
    private TemporaryFileManager? _temporaryFiles;
    private ServiceProvider? _services;
    private PluginStartup? _plugins;
    private AdapterStartup? _adapters;
    private IHostedService? _httpServer;
    private CoreConfigWatcher? _configWatcher;
    private ComponentFileWatcher? _componentWatcher;
    private AutoUpdateScheduler? _autoUpdates;

    public async Task RunAsync(HostOptions options)
    {
        CH.Info("ShiroBot 启动中...");
        CH.Info(BotMetadataProvider.StartupVersionText);
        RuntimeVersionBaseline.ReportIfOlder();

        _temporaryFiles = new TemporaryFileManager(Path.Combine(HostPaths.Root, "cache"));
        ApplyPendingDataImport(options);
        var config = await HostConfiguration.LoadAsync(HostPaths.Root, options.ConfigPath, logs).ConfigureAwait(false);
        if (config is null) return;

        _services = new ServiceCollection()
            .AddShiroBot(config, lifetime.PowerControl, logs, _temporaryFiles)
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        var (pluginRoot, adapterPaths) = _services.GetRequiredService<ComponentStartup>().Prepare(options);
        _plugins = _services.GetRequiredService<PluginStartup>();
        _adapters = _services.GetRequiredService<AdapterStartup>();
        var updates = _services.GetRequiredService<HostUpdates>();
        updates.Initialize();
        _plugins.Initialize(pluginRoot);
        _configWatcher = new CoreConfigWatcher(config.Manager.CoreConfigPath, config.Core,
            _services.GetRequiredService<BotContext>(), logs, config.Root);

        // A failed bind must leave all adapters and plugins inactive.
        _httpServer = _services.GetRequiredService<IHostedService>();
        await _httpServer.StartAsync(CancellationToken.None).ConfigureAwait(false);
        ReportApi(config.Core.Api);
        if (lifetime.ShutdownRequested.IsCompleted) return;

        await _adapters.LoadAsync(adapterPaths, lifetime.ShutdownRequested).ConfigureAwait(false);
        if (lifetime.ShutdownRequested.IsCompleted) return;

        // Watchers and scheduled updates must not race the initial adapter load.
        _componentWatcher = _adapters.WatchFiles(adapterPaths);
        _plugins.EnableHotReload();
        _autoUpdates = updates.StartScheduler();

        if (ShouldStartConsole(options, config.Core))
        {
            var console = _services.GetRequiredService<HostCommandHandler>();
            await console.StartAsync(lifetime.ExitConsole).ConfigureAwait(false);
            CH.Info("控制台已就绪，开始在后台加载插件...");
        }
        else
        {
            CH.Info("开始在后台加载插件...");
        }

        _plugins.StartLoading();
        if (await lifetime.ShutdownRequested.ConfigureAwait(false) == ShutdownReason.StopRequested)
            CH.Info("收到进程停止信号，正在安全退出...");
    }

    private static void ApplyPendingDataImport(HostOptions options)
    {
        var paths = DataMigrationPaths.Resolve(HostPaths.Root, options.ConfigPath, null, options.PluginDirectory);
        var outcome = DataMigrationService.ApplyPendingImport(paths);
        if (!outcome.Found) return;

        if (outcome.Applied && outcome.Result is { } result)
        {
            CH.Success(
                $"已应用暂存的数据迁移包（模式: {DataMigrationService.FormatMode(result.Mode)}，共写入 {result.TotalFilesApplied} 个文件）" +
                (result.PreserveApiConfig ? "，已保留本机 [api] 配置。" : "。"));
        }
        else
        {
            CH.Error("应用暂存的数据迁移包失败，已回滚原有文件: " + outcome.Error);
            if (!string.IsNullOrWhiteSpace(outcome.QuarantinedPath))
                CH.Warning("失败的迁移暂存目录已移至: " + outcome.QuarantinedPath);
        }
    }

    private static void ReportApi(ApiHostConfig api)
    {
        if (!api.Enable) return;
        CH.Success("API 地址: " + api.GetPrimaryBaseUrl());
        if (api.EnableDashboard) CH.WriteTerminalOnly("success", "Dashboard 地址（点击直接登录）: " + api.GetDashboardLoginUrl());
        CH.WriteTerminalOnly("warning", "API 鉴权密钥: " + api.Token);
    }

    private static bool ShouldStartConsole(HostOptions options, CoreConfig config)
    {
        var reasons = new List<string>();
        if (!Environment.UserInteractive || Console.IsInputRedirected || Console.IsOutputRedirected)
            reasons.Add("检测到非交互终端");
        if (options.NoConsole) reasons.Add("命令行参数 --no-console 已启用");
        if (config.DisableConsoleInput) reasons.Add("配置项 disable_console_input = true");
        if (reasons.Count == 0) return true;
        CH.Info($"已禁用控制台命令输入: {string.Join("，", reasons)}");
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        // Startup can fail at any step. Stop only the resources that were actually started.
        _autoUpdates?.Dispose();
        var pluginStop = _plugins?.BeginShutdownAsync() ?? Task.CompletedTask;
        _configWatcher?.Dispose();
        if (_componentWatcher is not null) await _componentWatcher.DisposeAsync().ConfigureAwait(false);
        await pluginStop.ConfigureAwait(false);

        if (_httpServer is not null)
            await StopAsync("停止宿主 API 服务", () => _httpServer.StopAsync(CancellationToken.None)).ConfigureAwait(false);
        if (_services is not null)
            await StopAsync("释放宿主服务", () => _services.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (_adapters is not null)
            await StopAsync("停止适配器", _adapters.StopAsync).ConfigureAwait(false);

        try
        {
            AvaloniaIntegration.Shutdown();
        }
        catch (Exception ex)
        {
            CH.Warning("关停 Avalonia 渲染服务时出现异常: " + ex.Message);
        }

        _temporaryFiles?.Dispose();
    }

    private static async Task StopAsync(string action, Func<Task> stop)
    {
        try
        {
            await stop().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            CH.Warning($"{action}时出现异常: {ex.Message}");
        }
    }
}
