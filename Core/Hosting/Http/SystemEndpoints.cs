using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Packages;
using ShiroBot.Update;

namespace ShiroBot.Hosting.Http;

internal sealed class SystemEndpoints(
    IOptions<ApiHostConfig> options,
    ConfigManager configManager,
    HostRuntimeState runtimeState,
    MessageActivityStore messageActivity,
    BotContext botContext,
    ContactDirectory contactDirectory,
    ModelPackageRegistry modelPackages,
    HostPowerControl powerControl) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        var config = options.Value;
        //鉴权
        api.MapGet("/auth", () => Results.Ok(new { ok = true }));

        //概览
        api.MapGet("/overview", () => Results.Ok(runtimeState.CreateOverview()));
        api.MapGet("/overview/activity", async (HttpContext context) =>
        {
            var query = context.Request.Query;
            var date = query.TryGetValue("date", out var dateValues) ? dateValues.ToString() : null;
            if (!string.IsNullOrWhiteSpace(date) && !MessageActivityStore.TryParseDate(date, out _))
                return Results.BadRequest(new ApiError("invalid_date", "日期格式必须是 YYYY-MM-DD。"));

            var adapter = query.TryGetValue("adapter", out var adapterValues) ? adapterValues.ToString() : null;
            var channel = query.TryGetValue("channel", out var channelValues) ? channelValues.ToString() : null;
            var limit = query.TryGetValue("limit", out var limitValues) &&
                        int.TryParse(limitValues.ToString(), out var parsedLimit)
                ? parsedLimit
                : 10;

            var accounts = await botContext.GetAdapterAccountsAsync(context.RequestAborted).ConfigureAwait(false);
            var listing = await contactDirectory.GetAsync(DirectoryKind.Groups, false, context.RequestAborted)
                .ConfigureAwait(false);
            var extraGroups = listing.Entries
                .GroupBy(entry => entry.Instance, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    group => group.Key,
                    group => (IReadOnlyList<(string Id, string? Name)>)[.. group.Select(item => (item.Id, item.Name))],
                    StringComparer.OrdinalIgnoreCase);

            var snapshot = messageActivity.Query(date, adapter, channel, limit, accounts, extraGroups);
            return Results.Ok(snapshot);
        });
        api.MapGet("/overview/activity/stream", async context =>
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-transform";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            try
            {
                await messageActivity.StreamAsync(context.Response.Body, context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                context.Abort();
            }
        });
        api.MapGet("/restart-notice", (string? scope) =>
            scope is null or "plugin" or "adapter"
                ? Results.Ok(runtimeState.CreateRestartNotice(scope))
                : Results.BadRequest(new { error = "invalid_scope", message = "scope 必须为 plugin 或 adapter。" }));

        // 重启 / 关机
        api.MapPost("/system/{action}", (string action) =>
        {
            var result = action.ToLowerInvariant() switch
            {
                "restart" => powerControl.Restart(),
                "shutdown" => powerControl.Shutdown(),
                _ => null
            };
            if (result is null) return Results.NotFound(new { ok = false, message = $"不支持的操作: {action}" });
            return result.Ok
                ? Results.Ok(new { ok = true, message = result.Message })
                : Results.Conflict(new { ok = false, message = result.Message });
        });

        api.MapGet("/models/list", () => Results.Ok(modelPackages.GetPackages().Select(model => new
        {
            id = model.Id,
            version = model.Version,
            assembly = model.AssemblyName,
            path = model.AssemblyPath,
            source = model.Source,
            reloadable = model.Reloadable
        })));

        MapUpdates(api);
        api.MapGet("/status", () => Results.Ok(new
        {
            name = "ShiroBot",
            started_at = runtimeState.StartedAt,
            uptime_seconds = (long)(DateTimeOffset.UtcNow - runtimeState.StartedAt).TotalSeconds,
            api = new
            {
                enabled = config.Enable,
                auth_enabled = true
            }
        }));
    }

    private void MapUpdates(RouteGroupBuilder api)
    {
        api.MapGet("/system/update", async (HttpContext context) =>
        {
            try
            {
                var check = await CheckAsync(context.RequestAborted).ConfigureAwait(false);
                return Results.Ok(new
                {
                    current_version = check.CurrentVersion,
                    latest_version = check.LatestVersion,
                    update_available = check.UpdateAvailable,
                    asset_name = check.AssetName,
                    release_url = check.ReleaseUrl,
                    release_notes = check.ReleaseNotes,
                    can_apply = check.CanApply,
                    reason = check.Reason
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException)
            {
                return Results.BadRequest(new { ok = false, message = "检查宿主更新失败: " + ex.Message });
            }
        });

        api.MapPost("/system/update", async (HttpContext context) =>
        {
            try
            {
                // Resolve the release on the server again; the client never supplies an executable URL.
                var check = await CheckAsync(context.RequestAborted).ConfigureAwait(false);
                if (!check.UpdateAvailable)
                    return Results.Ok(new { ok = true, restarting = false, message = check.Reason ?? "宿主已是最新版本。" });
                if (!check.CanApply)
                    return Results.BadRequest(new { ok = false, message = check.Reason });
                var result = await HostSelfUpdater
                    .ApplyAsync(check.AssetDownloadUrl!, powerControl, context.RequestAborted)
                    .ConfigureAwait(false);
                return result.Ok
                    ? Results.Ok(new { ok = true, restarting = true, message = result.Message })
                    : Results.Conflict(new { ok = false, message = result.Message });
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException)
            {
                return Results.BadRequest(new { ok = false, message = "宿主更新失败: " + ex.Message });
            }
        });

        api.MapPost("/system/update/upload", async (HttpContext context) =>
        {
            if (!context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Results.Unauthorized();

            const long maxBytes = 256L * 1024 * 1024;
            if (HostSelfUpdater.BlockedReason() is { } blocked)
                return Results.BadRequest(new { ok = false, message = blocked });
            if (context.Request.ContentType != "application/octet-stream")
                return Results.BadRequest(new { ok = false, message = "请选择 ShiroBot 单文件可执行程序。" });
            if (context.Request.ContentLength is > maxBytes)
                return Results.Json(new { ok = false, message = "主程序文件不能超过 256 MiB。" }, statusCode: 413);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = maxBytes;

            var result = await HostSelfUpdater
                .ApplyUploadAsync(context.Request.Body, powerControl, context.RequestAborted)
                .ConfigureAwait(false);
            return result.Ok
                ? Results.Ok(new { ok = true, restarting = true, message = result.Message })
                : Results.Conflict(new { ok = false, message = result.Message });
        });

        return;

        async Task<HostUpdateCheck> CheckAsync(CancellationToken token)
        {
            var config = await configManager.LoadCoreConfig().ConfigureAwait(false);
            return await HostSelfUpdater.CheckAsync(config.HostUpdateRepository, token).ConfigureAwait(false);
        }
    }
}
