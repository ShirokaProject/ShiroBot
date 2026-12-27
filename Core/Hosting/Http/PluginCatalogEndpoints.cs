using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Marketplace;
using ShiroBot.SDK.Plugin;
using static ShiroBot.Plugins.PluginCatalog;

namespace ShiroBot.Hosting.Http;

internal sealed class PluginCatalogEndpoints(PluginManager pluginManager, PluginMarketplaceCache pluginMarket) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/plugins/contract-abi", () => Results.Ok(PluginManager.GetContractAbiVersions()));
        api.MapGet("/plugins/list", () => Results.Ok(GetPluginListItems(pluginManager)));

        api.MapGet("/plugin-market/plugins", async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            try
            {
                var forceRefresh = context.Request.Query.TryGetValue("refresh", out var refreshValue) &&
                                   (refreshValue == "1" || string.Equals(refreshValue, "true",
                                       StringComparison.OrdinalIgnoreCase));
                var marketplace = await pluginMarket.GetAsync(
                    GetMarketplaceInstalledPlugins(pluginManager),
                    context.RequestAborted,
                    forceRefresh).ConfigureAwait(false);
                return Results.Json(marketplace);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                return Results.StatusCode(499);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new { error = "marketplace_unavailable", message = ex.Message },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        api.MapGet("/plugins/{id}", (string id) =>
        {
            var plugin = FindPluginListItem(pluginManager, id);
            if (plugin is null)
                return Results.NotFound(new { error = "plugin_not_found", message = $"未找到插件: {id}" });

            return Results.Ok(new
            {
                id = plugin.Id,
                name = plugin.Name,
                version = plugin.Version,
                enabled = plugin.Enable,
                author = plugin.Author,
                repo = plugin.Repo,
                description = plugin.Description,
                category = plugin.Category,
                listeners = FindLoadedPlugin(pluginManager, plugin.Id) is { } loaded
                    ? CreatePluginListeners(loaded)
                    : null
            });
        });
    }

    /// <summary>What a loaded plugin listens to, for its Dashboard details page.</summary>
    private static object CreatePluginListeners(LoadedPluginHandle plugin)
    {
        return new
        {
            group = plugin.GroupMessageRoutes.Select(Route).ToArray(),
            direct = plugin.DirectMessageRoutes.Select(Route).ToArray(),
            // Set when the plugin overrides its message hook or maps MessageEvent: it sees every message.
            group_all_messages = plugin.RequiresGroupMessageBroadcast,
            direct_all_messages = plugin.RequiresDirectMessageBroadcast,
            events = plugin.EventRoutes.Select(route => new
            {
                type = route.EventType.Name,
                full_type = route.EventType.FullName,
                platform_kind = route.PlatformKind,
                filtered = route.Filtered,
                description = route.Description
            }).ToArray()
        };

        static object Route(MessageRouteDescriptor route)
        {
            return new
            {
                match = route.MatchType switch
                {
                    MessageRouteMatchType.Exact => "exact",
                    MessageRouteMatchType.Prefix => "prefix",
                    _ => route.Condition switch
                    {
                        MessageRouteCondition.Mention => "mention",
                        MessageRouteCondition.MentionAll => "mention_all",
                        MessageRouteCondition.Reply => "reply",
                        MessageRouteCondition.Custom => "custom",
                        _ => "all"
                    }
                },
                pattern = route.Pattern,
                argument = route.ConditionArgument,
                description = route.Description
            };
        }
    }
}
