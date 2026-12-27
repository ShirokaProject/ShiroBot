using System.Text.Json.Nodes;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Update;

/// <summary>Checks installed versions and applies plugin updates before adapter updates.</summary>
internal sealed class ComponentAutoUpdater(
    CoreConfig config,
    PluginManager pluginManager,
    HostEventDispatcher eventDispatcher,
    AdapterPackageManager adapterPackages,
    AdapterManager adapterManager,
    AdapterMarketplaceCache marketplace,
    ComponentReloadCoordinator reloadCoordinator,
    HostRuntimeState runtimeState)
{
    public async Task<(List<StagedComponentUpdate> Pending, List<string> Retained)> UpdateAsync(
        AutoUpdateReport report, CancellationToken cancellationToken)
    {
        var pending = new List<StagedComponentUpdate>();
        // A retained plugin already runs its new version, but the old assembly is still in memory.
        var retained = new List<string>();
        if (report.IsCommand || config.Update.Plugins)
            await UpdatePluginsAsync(report, pending, retained, cancellationToken).ConfigureAwait(false);
        if (report.IsCommand || config.Update.Adapters)
            await UpdateAdaptersAsync(report, pending, cancellationToken).ConfigureAwait(false);
        return (pending, retained);
    }

    /// <summary>
    ///     Checks each staged plugin and adapter against what the restarted host is running: on its new version it
    ///     counts as updated, otherwise the replacement or the load failed and the owners are told which.
    /// </summary>
    public void ReportStaged(AutoUpdateReport report, IEnumerable<StagedComponentUpdate> staged)
    {
        var plugins = pluginManager.GetLoadedPluginSnapshot();
        var adapters = adapterPackages.List();
        foreach (var item in staged)
        {
            string? running;
            string? loadError = null;
            if (item.Kind == StagedComponentUpdate.Adapter)
            {
                running = adapters.FirstOrDefault(package =>
                    string.Equals(package.Id, item.Id, StringComparison.OrdinalIgnoreCase))?.Version;
            }
            else
            {
                running = plugins.FirstOrDefault(plugin =>
                    string.Equals(plugin.Name, item.Id, StringComparison.OrdinalIgnoreCase))?.Version;
                if (running is null) loadError = pluginManager.GetPluginLoadError(item.Id);
            }

            if (running is not null && !Updater.IsNewerVersion(item.To, running))
                report.Updated(item.Label, item.From, running, AutoUpdateReport.KindOf(item));
            else if (running is not null)
                report.Add($"{item.Label} 替换为 {item.To} 失败，仍是 {running}，下次启动会重试，详情见宿主日志。", true, AutoUpdateReport.KindOf(item));
            else
                report.Add($"{item.Label} {item.To} 加载失败: {loadError ?? "请检查宿主日志。"}", true, AutoUpdateReport.KindOf(item));
        }
    }

    private async Task UpdatePluginsAsync(AutoUpdateReport report, List<StagedComponentUpdate> pending,
        List<string> retained, CancellationToken cancellationToken)
    {
        foreach (var plugin in pluginManager.GetLoadedPluginSnapshot()
                     .Where(plugin => !string.IsNullOrWhiteSpace(plugin.GithubRepo)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AutoUpdatePolicy.IsExcluded(config.Update.ExcludePlugins, plugin.Name))
            {
                BotLog.Info($"插件 {plugin.Name} 已设为不自动更新，跳过。");
                continue;
            }

            try
            {
                var (update, native) = await Updater.CheckPluginFilesAsync(plugin.GithubRepo!, plugin.Version,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (update is null) continue;
                if (report.SkipMajor("plugin:" + plugin.Name, "插件 " + plugin.Name, plugin.Version,
                        update.LatestVersion, OwnerNotificationKind.PluginUpdate)) continue;
                if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl) || string.IsNullOrWhiteSpace(update.AssetName))
                {
                    report.Add($"插件 {plugin.Name} 有新版本 {update.LatestVersion}，但 release 中没有可用的 zip 或 dll 插件包，已跳过。", true, OwnerNotificationKind.PluginUpdate);
                    continue;
                }

                var result = await PluginUpdateService.ApplyAsync(pluginManager, eventDispatcher, config.PluginRoutes,
                        plugin.Name, update.AssetDownloadUrl, update.AssetName, update.LatestVersion, cancellationToken, native)
                    .ConfigureAwait(false);
                if (!result.PendingRestart)
                {
                    // What the host now runs, not the release tag: the two can differ.
                    var running = pluginManager.GetLoadedPluginSnapshot().FirstOrDefault(loaded =>
                        string.Equals(loaded.Name, plugin.Name, StringComparison.OrdinalIgnoreCase))?.Version;
                    report.Updated("插件 " + plugin.Name, plugin.Version, running ?? update.LatestVersion, OwnerNotificationKind.PluginUpdate);
                    if (result.AssemblyRetained) retained.Add("插件 " + plugin.Name);
                    continue;
                }

                BotLog.Warning(result.Message);
                runtimeState.RecommendRestart("plugin-update:" + plugin.Name, result.Message);
                pending.Add(new StagedComponentUpdate(StagedComponentUpdate.Plugin, plugin.Name, plugin.Version,
                    update.LatestVersion, report.RequestedBy));
            }
            catch (Exception ex) when (!AutoUpdateRunner.IsCancellation(ex, cancellationToken))
            {
                report.Add($"插件 {plugin.Name} 自动更新失败: {ex.Message}", true, OwnerNotificationKind.PluginUpdate);
            }
        }
    }

    private async Task UpdateAdaptersAsync(AutoUpdateReport report, List<StagedComponentUpdate> pending,
        CancellationToken cancellationToken)
    {
        var installed = adapterPackages.List();
        if (installed.Count == 0) return;
        JsonArray entries;
        try
        {
            entries = await marketplace.GetAsync(cancellationToken, forceRefresh: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (!AutoUpdateRunner.IsCancellation(ex, cancellationToken))
        {
            report.Add("适配器市场读取失败，本次未检查适配器更新: " + ex.Message, true, OwnerNotificationKind.AdapterUpdate);
            return;
        }

        foreach (var package in installed)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (AutoUpdatePolicy.IsExcluded(config.Update.ExcludeAdapters, package.Id))
            {
                BotLog.Info($"适配器 {package.Id} 已设为不自动更新，跳过。");
                continue;
            }

            var entry = entries.OfType<JsonObject>().FirstOrDefault(entry =>
                string.Equals(entry["id"]?.GetValue<string>(), package.Id, StringComparison.OrdinalIgnoreCase));
            var hasRelease = entry?["release"]?["version"]?.GetValue<string>() is { Length: > 0 } version &&
                             entry["release"]?["prerelease"]?.GetValue<bool>() != true &&
                             Updater.IsNewerVersion(version, package.Version);
            if (!hasRelease) continue;
            var latest = entry!["release"]!["version"]!.GetValue<string>();
            if (report.SkipMajor("adapter:" + package.Id, "适配器 " + package.Id, package.Version, latest, OwnerNotificationKind.AdapterUpdate)) continue;
            if (MarketRelease.From(entry) is not { } release)
            {
                report.Add($"适配器 {package.Id} 有新版本 {entry["release"]!["version"]}，但市场中没有可下载的包，已跳过。", true, OwnerNotificationKind.AdapterUpdate);
                continue;
            }

            try
            {
                var (probe, outcome) = await AdapterPackageInstaller.InstallFromAssetAsync(adapterPackages,
                    adapterManager,
                    reloadCoordinator, runtimeState, release.AssetUrl, release.AssetName, release.Sha256, package.Id,
                    package.Enabled,
                    cancellationToken).ConfigureAwait(false);
                if (outcome.PendingRestart)
                {
                    BotLog.Warning($"适配器 {package.Id} 当前版本无法热替换，{probe.Version} 已暂存，将在重启宿主时替换。");
                    pending.Add(new StagedComponentUpdate(StagedComponentUpdate.Adapter, package.Id, package.Version,
                        probe.Version, report.RequestedBy));
                }
                else if (outcome.Result!.StartError is { } startError)
                {
                    report.Add($"适配器 {package.Id} 已更新到 {probe.Version}，但启动失败: {startError}", true, OwnerNotificationKind.AdapterUpdate);
                }
                else
                {
                    report.Updated("适配器 " + package.Id, package.Version, probe.Version, OwnerNotificationKind.AdapterUpdate);
                }
            }
            catch (Exception ex) when (!AutoUpdateRunner.IsCancellation(ex, cancellationToken))
            {
                report.Add($"适配器 {package.Id} 自动更新失败: {ex.Message}", true, OwnerNotificationKind.AdapterUpdate);
            }
        }
    }
}
