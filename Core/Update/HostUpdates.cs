using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Adapters;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Marketplace;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Update;

internal static class HostUpdateServices
{
    public static IServiceCollection AddHostUpdates(this IServiceCollection services, string cacheDirectory)
    {
        services.AddSingleton(_ => new SkippedMajorNotices(Path.Combine(cacheDirectory, "auto-update-skipped-major.json")));
        services.AddSingleton(_ => new HostUpdateResume(Path.Combine(cacheDirectory, "auto-update-resume.json")));
        services.AddSingleton(MarketplaceClient.Shared);
        services.AddSingleton<AdapterMarketplaceCache>();
        services.AddSingleton(provider => new PluginMarketplaceCache(
            provider.GetRequiredService<MarketplaceClient>(), cacheDirectory));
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
    BotContext bot,
    OwnerNotifier notifier,
    PluginManager plugins,
    HostEventDispatcher events,
    AutoUpdateRunner runner)
{
    public void Initialize()
    {
        Updater.Initialize(notifier.NotifyAsync, config.Core.GithubProxy);
        Updater.HostUpdateApplier = ApplyHostUpdateAsync;
        Updater.PluginUpdateApplier = ApplyPluginUpdateAsync;
    }

    public AutoUpdateScheduler StartScheduler()
    {
        var scheduler = new AutoUpdateScheduler(config.Core, runner.RunAsync,
            Path.Combine(config.CacheDirectory, "auto-update-last-run"));
        if (config.Core.Update.Any)
            CH.Info($"已开启自动更新，每天 {config.Core.Update.Time} 检查更新。");
        scheduler.TryRunNow(runner.ResumeAsync);
        events.TryHandleOwnerCommand = message => TryHandleOwnerCommand(message, scheduler);
        return scheduler;
    }

    private bool TryHandleOwnerCommand(MessageEvent message, AutoUpdateScheduler scheduler)
    {
        if (!config.Core.Update.OwnerCommands || message.InstanceId is not { } instanceId ||
            message.Segments.Any(segment => segment is not TextSegment)) return false;

        var text = message.GetPlainText().Trim();
        if (text is not ("#更新" or "#更新插件")) return false;
        var owner = new UserReference(instanceId, message.Sender.Id);
        if (!bot.IsOwner(owner)) return false;

        // Reloading the receiving adapter drains its dispatches. Leave this dispatch immediately and
        // carry only the owner's identity into the update, without the adapter's execution context.
        var command = new OwnerUpdateCommand(owner, HostOnly: text == "#更新");
        using (ExecutionContext.SuppressFlow())
        {
            if (!power.IsRequested && scheduler.TryRunNow(token =>
                    Task.Run(() => runner.RunCommandAsync(command, token), token))) return true;
        }

        _ = notifier.ReplyToOwnerAsync(owner, "已有更新或重启正在进行，请稍后再试。", CancellationToken.None);
        return true;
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
