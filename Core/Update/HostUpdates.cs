using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Plugins;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Update;

internal static class HostUpdateServices
{
    public static IServiceCollection AddHostUpdates(this IServiceCollection services, string cacheDirectory)
    {
        services.AddSingleton(_ => new SkippedMajorNotices(Path.Combine(cacheDirectory, "auto-update-skipped-major.json")));
        services.AddSingleton(_ => new HostUpdateResume(Path.Combine(cacheDirectory, "auto-update-resume.json")));
        services.AddSingleton<ComponentAutoUpdater>();
        services.AddSingleton<AutoUpdateRunner>();
        services.AddSingleton<HostUpdates>();
        return services;
    }
}

/// <summary>Wire SDK requests before loading components. Start scheduling only after adapters are ready.</summary>
internal sealed class HostUpdates(
    HostConfiguration config,
    HostPowerControl power,
    OwnerNotify notifyOwners,
    PluginManager plugins,
    HostEventDispatcher events,
    AutoUpdateRunner runner)
{
    public void Initialize()
    {
        Updater.Initialize(notifyOwners, config.Core.GithubProxy);
        Updater.HostUpdateApplier = ApplyHostUpdateAsync;
        Updater.PluginUpdateApplier = ApplyPluginUpdateAsync;
    }

    public AutoUpdateScheduler StartScheduler()
    {
        var scheduler = new AutoUpdateScheduler(config.Core, runner.RunAsync,
            Path.Combine(config.CacheDirectory, "auto-update-last-run"));
        if (config.Core.Update.Any)
            CH.Info($"已开启自动更新，每天 {config.Core.Update.Time} 检查更新。");
        _ = scheduler.RunNowAsync(runner.ResumeAsync);
        return scheduler;
    }

    private async Task ApplyHostUpdateAsync(string assetUrl, CancellationToken cancellationToken)
    {
        var result = await HostSelfUpdater.ApplyAsync(assetUrl, power, cancellationToken).ConfigureAwait(false);
        if (!result.Ok) throw new InvalidOperationException(result.Message);
    }

    private async Task ApplyPluginUpdateAsync(PluginUpdateRequest request, PluginNativeAsset? native,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.AssetDownloadUrl))
            throw new InvalidOperationException("插件更新缺少下载地址。");
        var assetName = Path.GetFileName(new Uri(request.AssetDownloadUrl).LocalPath);
        var result = await PluginUpdateService.ApplyAsync(plugins, events, config.Core.PluginRoutes,
            request.PluginName, request.AssetDownloadUrl, assetName, request.LatestVersion, cancellationToken, native)
            .ConfigureAwait(false);
        BotLog.Info(result.Message);
    }
}
