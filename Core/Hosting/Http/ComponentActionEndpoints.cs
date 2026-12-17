using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using ShiroBot.Adapters;
using ShiroBot.Configuration;
using ShiroBot.Plugins;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Hosting.Http;

internal sealed class ComponentActionEndpoints(IOptions<ApiHostConfig> options, PluginManager pluginManager,
    AdapterManager adapterManager) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        MapPluginActions(api);
        MapAdapterActions(api);
    }

    private void MapPluginActions(RouteGroupBuilder api)
    {
        var config = options.Value;
        api.MapGet("/plugins/{id}/actions", async (string id, HttpContext context) =>
        {
            if (!ApiAuthentication.IsBearerAuthorized(context, config))
                return Results.Json(new ApiError("unauthorized", "A Bearer API key is required."),
                    statusCode: StatusCodes.Status401Unauthorized);

            var plugin = PluginCatalog.FindLoadedPlugin(pluginManager, id);
            if (plugin is null)
                return Results.NotFound(new { error = "plugin_not_found", message = $"未找到已加载插件: {id}" });

            try
            {
                var listed = await PluginActions.ListAsync(plugin).ConfigureAwait(false);
                if (listed is null)
                    return Results.Conflict(new { error = "plugin_unloading", message = $"插件 {id} 正在卸载。" });

                var actions = listed
                    .Select(action => new
                    {
                        id = action.Id,
                        label = action.Label,
                        description = action.Description,
                        tone = NormalizeActionTone(action.Tone),
                        requires_confirmation = action.RequiresConfirmation,
                        confirmation_text = action.ConfirmationText
                    })
                    .ToArray();

                return Results.Ok(new { actions });
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (Exception ex)
            {
                BotLog.Error($"读取插件 Dashboard actions 失败: {plugin.Name} - {ex.Message}");
                return Results.Json(
                    new { error = "action_provider_failed", message = $"插件操作列表读取失败: {ex.Message}" },
                    statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        api.MapPost("/plugins/{id}/actions/{actionId}", async (string id, string actionId, HttpContext context) =>
        {
            if (!ApiAuthentication.IsBearerAuthorized(context, config))
                return Results.Json(new ApiError("unauthorized", "A Bearer API key is required."),
                    statusCode: StatusCodes.Status401Unauthorized);

            var plugin = PluginCatalog.FindLoadedPlugin(pluginManager, id);
            if (plugin is null || !plugin.Supports<IPluginActionProvider>())
                return Results.NotFound(new { error = "action_not_found", message = $"插件 {id} 未提供该操作。" });

            try
            {
                var outcome = await PluginActions.ExecuteAsync(plugin, actionId, context.RequestAborted)
                    .ConfigureAwait(false);
                return outcome.Status switch
                {
                    PluginActionStatus.Done => Results.Ok(new
                    {
                        ok = outcome.Result!.Ok,
                        message = outcome.Message,
                        refresh = outcome.Result.Refresh,
                        title = outcome.Result.Title ?? outcome.Action!.Label,
                        details = outcome.Result.Details
                    }),
                    PluginActionStatus.ActionNotFound => Results.NotFound(new
                        { error = "action_not_found", message = outcome.Message }),
                    PluginActionStatus.Unloading => Results.Conflict(new
                        { error = "plugin_unloading", message = outcome.Message }),
                    _ => Results.Json(new { ok = false, message = outcome.Message, refresh = false },
                        statusCode: StatusCodes.Status500InternalServerError)
                };
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
        });
    }

    private void MapAdapterActions(RouteGroupBuilder api)
    {
        api.MapGet("/adapters/{id}/actions", async (string id, HttpContext context) =>
        {
            if (!ApiAuthentication.IsBearerAuthorized(context, options.Value)) return Results.Unauthorized();
            try
            {
                var actions = await adapterManager.GetActionsAsync(id, context.RequestAborted);
                return Results.Ok(new { actions = actions.Select(x => new
                {
                    id = x.Id, label = x.Label, description = x.Description, tone = NormalizeActionTone(x.Tone),
                    requires_confirmation = x.RequiresConfirmation, confirmation_text = x.ConfirmationText
                }) });
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = "adapter_not_found", message = ex.Message }); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (Exception ex) { return Results.Json(new { error = "action_provider_failed", message = ex.Message }, statusCode: 500); }
        });
        api.MapPost("/adapters/{id}/actions/{actionId}", async (string id, string actionId, HttpContext context) =>
        {
            if (!ApiAuthentication.IsBearerAuthorized(context, options.Value)) return Results.Unauthorized();
            try
            {
                var result = await adapterManager.ExecuteActionAsync(id, actionId, context.RequestAborted);
                return Results.Ok(new { ok = result.Ok, message = result.Message, refresh = result.Refresh, title = result.Title, details = result.Details });
            }
            catch (KeyNotFoundException ex) { return Results.NotFound(new { error = "action_not_found", message = ex.Message }); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { return Results.StatusCode(499); }
            catch (Exception ex) { return Results.Json(new { ok = false, message = ex.Message, refresh = false }, statusCode: 500); }
        });
    }

    private static string NormalizeActionTone(string? tone)
    {
        return tone?.Trim().ToLowerInvariant() switch
        {
            "primary" => "primary",
            "danger" => "danger",
            _ => "default"
        };
    }

}
