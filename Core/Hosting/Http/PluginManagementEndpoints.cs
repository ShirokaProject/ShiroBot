using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;
using ShiroBot.Update;
using static ShiroBot.Update.PluginUpdateService;

namespace ShiroBot.Hosting.Http;

internal sealed class PluginManagementEndpoints(
    PluginManager pluginManager,
    HostEventDispatcher eventDispatcher,
    PluginRouteConfig routePolicy,
    HostRuntimeState runtimeState) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        api.MapPost("/plugins/{id}/enable", EnableAsync);
        api.MapPost("/plugins/{id}/disable", DisableAsync);
        api.MapPost("/plugins/{id}/delete", DeleteAsync);
        api.MapPost("/plugins/{id}/update", UpdateAsync);
    }

    private async Task<IResult> EnableAsync(string id)
    {
        var gate = GetOperationLock(id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (PluginCatalog.FindLoadedPlugin(pluginManager, id) is not null)
                return Results.Ok(new { ok = true, message = $"插件 {id} 已启用" });

            RestoreDisabledPluginFile(pluginManager, id);
            if (pluginManager.ResolvePluginLoadCandidates(pluginManager.PluginRootPath, id).Count == 0)
                return Results.NotFound(new { ok = false, message = $"未找到插件文件: {id}" });

            await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, id)
                .ConfigureAwait(false);
            var loaded = PluginCatalog.FindLoadedPlugin(pluginManager, id);
            return loaded is null
                ? Results.Conflict(new
                    { ok = false, error = "plugin_load_failed", message = $"插件 {id} 未能加载，请检查运行日志。" })
                : Results.Ok(new { ok = true, message = $"插件 {loaded.Name} 已启用" });
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IResult> DisableAsync(string id)
    {
        var gate = GetOperationLock(id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var plugin = PluginCatalog.FindLoadedPlugin(pluginManager, id);
            var targetPath = plugin?.AssemblyPath
                             ?? pluginManager.ResolveFirstPluginLoadCandidate(id);
            if (targetPath is null && FindDisabledPluginFile(pluginManager, id) is not null)
                return Results.Ok(new { ok = true, message = $"插件 {id} 已禁用" });

            if (string.IsNullOrWhiteSpace(targetPath))
                return Results.NotFound(new { ok = false, message = $"未找到插件文件: {id}" });

            if (plugin is not null && !await pluginManager.ScheduleUnloadPluginByName(eventDispatcher, plugin.Name)
                    .ConfigureAwait(false))
                return Results.Conflict(new { ok = false, message = $"插件 {plugin.Name} 未能正常卸载，未禁用文件。" });

            try
            {
                DisableInstalledEntry(pluginManager, targetPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Conflict(new
                    { ok = false, message = $"插件已卸载，但 DLL 文件仍被占用，请稍后重试: {ex.Message}" });
            }

            return Results.Ok(new { ok = true, message = $"插件 {plugin?.Name ?? id} 已禁用" });
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IResult> DeleteAsync(string id)
    {
        var gate = GetOperationLock(id);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var plugin = PluginCatalog.FindLoadedPlugin(pluginManager, id);
            var targetPath = plugin?.AssemblyPath
                             ?? pluginManager.ResolveFirstPluginLoadCandidate(id)
                             ?? FindDisabledPluginFile(pluginManager, id);
            if (string.IsNullOrWhiteSpace(targetPath))
                return StagedComponentUpdates.HasStagedDeletion(pluginManager.PluginRootPath, id)
                    ? Results.Ok(new
                    {
                        ok = true, pending_restart = true, pending_delete = true,
                        message = $"插件 {id} 已登记删除任务，将在下次重启宿主时删除。"
                    })
                    : Results.NotFound(new { ok = false, message = $"未找到插件文件: {id}" });

            var canonicalId = plugin?.Name ?? pluginManager.TryProbePluginInfoFile(targetPath)?.Id ?? id;
            // A plugin others still use keeps running, so recording its deletion would only break them
            // at the next start. The owner has to remove or unload the dependents first.
            if (plugin is not null && pluginManager.GetLoadedDependents(plugin.Name) is { Count: > 0 } dependents)
                return Results.Conflict(new
                {
                    ok = false, error = "plugin_in_use",
                    message = $"插件 {canonicalId} 正被以下插件依赖，请先停用或删除它们: {string.Join(", ", dependents)}"
                });
            var deletion = GetPluginDeleteTarget(pluginManager.PluginRootPath, targetPath, canonicalId);
            // Persist intent before unloading, so interruption cannot resurrect a staged package.
            StagedComponentUpdates.StageDeletion(pluginManager.PluginRootPath, canonicalId, deletion.Path,
                deletion.Directory);
            foreach (var request in Updater.GetPendingUpdates().Where(request =>
                         request.Target == UpdateTarget.Plugin &&
                         string.Equals(request.Name, canonicalId, StringComparison.OrdinalIgnoreCase)))
                Updater.CancelUpdate(request.Id);

            if (plugin is not null)
                switch (await pluginManager.UnloadPluginAsync(eventDispatcher, plugin.Name)
                            .ConfigureAwait(false))
                {
                    case PluginUnloadOutcome.BlockedByDependents:
                        StagedComponentUpdates.DiscardStaged(pluginManager.PluginRootPath, canonicalId);
                        return Results.Conflict(new
                        {
                            ok = false, error = "plugin_in_use",
                            message = $"插件 {canonicalId} 正被其他插件依赖，请先停用或删除依赖它的插件。"
                        });
                    case PluginUnloadOutcome.TimedOut:
                        return PendingDeletion("插件未在限定时间内完成卸载，它的代码可能仍在运行。");
                    case PluginUnloadOutcome.ShuttingDown:
                        return PendingDeletion("宿主正在退出。");
                    // Failed: OnUnload threw, but the instance is torn down and loaded from a shadow copy,
                    // so its files can go now instead of lingering until a restart.
                }

            pluginManager.SuppressWatcherPath(deletion.Path);
            try
            {
                if (deletion.Directory) Directory.Delete(deletion.Path, true);
                else File.Delete(deletion.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return PendingDeletion(ex.Message);
            }

            try
            {
                StagedComponentUpdates.DiscardStaged(pluginManager.PluginRootPath, canonicalId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return PendingDeletion(ex.Message);
            }

            return Results.Ok(new { ok = true, message = $"插件 {canonicalId} 已删除" });

            IResult PendingDeletion(string reason)
            {
                runtimeState.RecommendRestart("plugin-delete:" + canonicalId,
                    $"插件 {canonicalId} 的删除任务尚未完成，需要重启宿主完成清理。");
                return Results.Ok(new
                {
                    ok = true,
                    pending_restart = true,
                    pending_delete = true,
                    reason,
                    message = $"插件 {canonicalId} 暂时无法删除，已登记删除任务，将在下次重启宿主时删除。"
                });
            }
        }
        catch (Exception ex)
        {
            return Results.Conflict(new { ok = false, error = "plugin_delete_failed", message = ex.Message });
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IResult> UpdateAsync(string id, HttpContext context)
    {
        // An installed plugin that failed to load is exactly the one an update may fix.
        var loadedPlugin = PluginCatalog.FindLoadedPlugin(pluginManager, id);
        // A disabled plugin can be updated too; it stays disabled afterwards.
        var installedInfo = loadedPlugin is not null ? null
            : pluginManager.ResolveFirstPluginLoadCandidate(id) is { } path ? pluginManager.TryProbePluginInfoFile(path)
            : FindDisabledPluginFile(pluginManager, id) is { } disabledPath
                ? TryProbeDisabledPluginInfo(pluginManager, disabledPath)
                : null;
        if (loadedPlugin is null && installedInfo is null)
            return Results.NotFound(new { ok = false, message = $"未找到已安装插件: {id}" });
        var plugin = new
        {
            Name = loadedPlugin?.Name ?? installedInfo!.Id,
            GithubRepo = loadedPlugin?.GithubRepo ?? installedInfo?.GithubRepo,
            Version = loadedPlugin?.Version ?? installedInfo!.Version
        };

        if (string.IsNullOrWhiteSpace(plugin.GithubRepo))
            return Results.BadRequest(new { ok = false, message = $"插件 {plugin.Name} 未配置 GithubRepo" });

        try
        {
            var (update, native) = await Updater.CheckPluginFilesAsync(
                plugin.GithubRepo,
                plugin.Version,
                cancellationToken: context.RequestAborted).ConfigureAwait(false);
            if (update is null) return Results.Ok(new { ok = true, message = $"插件 {plugin.Name} 已是最新版本" });

            if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl) ||
                string.IsNullOrWhiteSpace(update.AssetName))
                return Results.BadRequest(new
                    { ok = false, message = $"插件 {plugin.Name} 有新版本，但 release 中没有可用的 zip 或 dll 插件包" });

            var result = await PluginUpdateService.ApplyAsync(pluginManager, eventDispatcher, routePolicy,
                plugin.Name, update.AssetDownloadUrl, update.AssetName, update.LatestVersion,
                context.RequestAborted, native).ConfigureAwait(false);
            if (result.PendingRestart)
                runtimeState.RecommendRestart("plugin-update:" + plugin.Name, result.Message);
            return Results.Ok(new
            {
                ok = true,
                pending_restart = result.PendingRestart,
                reason = result.Reason,
                message = result.Message,
                current_version = update.CurrentVersion,
                latest_version = update.LatestVersion,
                release_url = update.ReleaseUrl
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException
                                       or HttpRequestException)
        {
            return Results.BadRequest(new { ok = false, message = $"插件 {plugin.Name} 更新失败: {ex.Message}" });
        }
    }

    private static (string Path, bool Directory) GetPluginDeleteTarget(string pluginRootPath, string targetPath,
        string pluginName)
    {
        var pluginRoot = Path.GetFullPath(pluginRootPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fullTargetPath = Path.GetFullPath(targetPath);
        if (!fullTargetPath.StartsWith(pluginRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(
                Path.GetDirectoryName(fullTargetPath)
                    ?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), pluginRoot,
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("拒绝删除插件目录之外的文件");

        var parentDirectory = Path.GetDirectoryName(fullTargetPath);
        if (string.IsNullOrWhiteSpace(parentDirectory)) throw new InvalidOperationException("无法解析插件文件目录");

        var normalizedParent = Path.GetFullPath(parentDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fileNameWithoutExtension = Path.GetFileNameWithoutExtension(fullTargetPath);
        var parentName = new DirectoryInfo(normalizedParent).Name;
        var isPluginSubDirectory = !string.Equals(normalizedParent, pluginRoot, StringComparison.OrdinalIgnoreCase) &&
                                   (string.Equals(parentName, pluginName, StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(parentName, fileNameWithoutExtension,
                                        StringComparison.OrdinalIgnoreCase));

        return isPluginSubDirectory ? (normalizedParent, true) : (fullTargetPath, false);
    }

}
