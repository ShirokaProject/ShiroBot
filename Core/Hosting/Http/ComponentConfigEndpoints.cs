using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Configuration;

namespace ShiroBot.Hosting.Http;

internal sealed class ComponentConfigEndpoints(ComponentConfigService configs, PluginRouteService routes)
    : IHostApiEndpoints
{
    private const int MaxRawConfigLength = 1024 * 1024;

    public void Map(RouteGroupBuilder api)
    {
        api.MapGet("/plugins/{id}/config", (string id) =>
        {
            var plugin = configs.FindPlugin(id);
            return plugin is null ? MissingPlugin(id) : Results.Ok(new
            {
                plugin_id = plugin.Id,
                config = plugin.Read(),
                schema = plugin.Schema,
                routes = routes.Describe(plugin.Id, plugin.DeclaredPriority),
                raw_config = plugin.HasConfig
            });
        });
        api.MapPatch("/plugins/{id}/config", PatchPluginAsync);

        api.MapGet("/adapters/{id}/config", (string id) =>
        {
            var adapter = configs.FindAdapter(id);
            if (adapter is null) return MissingAdapter(id);
            var values = adapter.Read();
            return Results.Ok(new
            {
                adapter_id = adapter.Id,
                config = values,
                schema = adapter.Schema,
                apply_status = configs.IsLoaded(adapter) ? "loaded" : "pending_start",
                raw_config = values.Count > 0 || adapter.Schema.Length > 0
            });
        });
        api.MapPatch("/adapters/{id}/config", PatchAdapterAsync);

        api.MapGet("/plugins/{id}/config/raw", (string id) =>
            configs.FindPlugin(id) is { } plugin ? ReadRaw(plugin) : MissingPlugin(id));
        api.MapGet("/adapters/{id}/config/raw", (string id) =>
            configs.FindAdapter(id) is { } adapter ? ReadRaw(adapter) : MissingAdapter(id));
        api.MapPut("/plugins/{id}/config/raw", async (string id, HttpContext context) =>
            configs.FindPlugin(id) is { } plugin ? await PutRawAsync(plugin, context) : MissingPlugin(id));
        api.MapPut("/adapters/{id}/config/raw", async (string id, HttpContext context) =>
            configs.FindAdapter(id) is { } adapter ? await PutRawAsync(adapter, context) : MissingAdapter(id));
    }

    private async Task<IResult> PatchPluginAsync(string id, HttpContext context)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_json", message = "插件配置更新内容不是有效 JSON。" });
        }

        using (document)
        {
            var body = document.RootElement;
            if (body.ValueKind != JsonValueKind.Object)
                return Results.BadRequest(new { error = "invalid_request", message = "插件配置更新内容必须是对象。" });

            var plugin = configs.FindPlugin(id);
            if (plugin is null) return MissingPlugin(id);

            var saved = false;
            try
            {
                // Reject invalid host policy before touching the plugin's TOML.
                var policy = body.TryGetProperty("routes", out var routePatch)
                    ? PluginRouteService.Parse(routePatch) : null;
                string? status = null;
                if (body.TryGetProperty("config", out var patch))
                {
                    configs.SavePatch(plugin, patch);
                    saved = true;
                    status = await configs.ApplyAsync(plugin).ConfigureAwait(false);
                }

                if (policy is not null) routes.Apply(plugin.Id, policy);
                return Results.Ok(new
                {
                    ok = true,
                    plugin_id = plugin.Id,
                    config = plugin.Read(),
                    schema = plugin.Schema,
                    config_apply_status = status,
                    routes = routes.Describe(plugin.Id, plugin.DeclaredPriority)
                });
            }
            catch (InvalidOperationException ex) when (!saved)
            {
                return InvalidConfig(ex);
            }
            catch (Exception ex)
            {
                return ApplyFailed(ex, saved);
            }
        }
    }

    private async Task<IResult> PatchAdapterAsync(string id, HttpContext context)
    {
        var adapter = configs.FindAdapter(id);
        if (adapter is null) return MissingAdapter(id);
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        }
        catch (JsonException)
        {
            return Results.BadRequest(new { error = "invalid_json", message = "Adapter 配置更新内容不是有效 JSON。" });
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("config", out var patch))
                return Results.BadRequest(new { error = "invalid_request", message = "请求必须包含 config 对象。" });

            var saved = false;
            try
            {
                configs.SavePatch(adapter, patch);
                saved = true;
                var status = await configs.ApplyAsync(adapter).ConfigureAwait(false);
                return Results.Ok(new
                {
                    ok = true,
                    adapter_id = adapter.Id,
                    config = adapter.Read(),
                    schema = adapter.Schema,
                    apply_status = status
                });
            }
            catch (InvalidOperationException ex) when (!saved)
            {
                return InvalidConfig(ex);
            }
            catch (Exception ex)
            {
                return ApplyFailed(ex, saved);
            }
        }
    }

    private static IResult MissingPlugin(string id) =>
        Results.NotFound(new { error = "plugin_not_found", message = $"未找到插件: {id}" });

    private static IResult MissingAdapter(string id) =>
        Results.NotFound(new { error = "adapter_not_found", message = $"未找到 Adapter: {id}" });

    private static IResult InvalidConfig(Exception ex) =>
        Results.BadRequest(new { error = "invalid_config", message = ex.Message });

    private static IResult ApplyFailed(Exception ex, bool saved) =>
        Results.Conflict(new { error = "config_apply_failed", message = ex.Message, saved });

    private static IResult NoConfig(ComponentConfigTarget target)
    {
        var noun = target.IsAdapter ? "适配器" : "插件";
        return Results.BadRequest(new { error = "no_config", message = $"这个{noun}没有配置文件，不能编辑 config.toml。" });
    }

    private static IResult ReadRaw(ComponentConfigTarget target) => target.HasConfig
        ? Results.Ok(CreateRawConfigResponse(target.ReadRaw()))
        : NoConfig(target);

    private async Task<IResult> PutRawAsync(ComponentConfigTarget target, HttpContext context)
    {
        if (!target.HasConfig) return NoConfig(target);
        var (request, error) = await ReadRawConfigRequestAsync(context).ConfigureAwait(false);
        if (error is not null) return error;

        var content = request!.Content!;
        if (ComponentConfigService.SaveRaw(target, content, request.Revision, context.RequestAborted) is { } current)
            return Results.Conflict(new
            {
                error = "config_changed", message = "配置文件已被其他地方修改，请重新加载后再编辑。", content = current,
                revision = ComponentConfigFile.GetRevision(current)
            });

        try
        {
            var status = await configs.ApplyAsync(target).ConfigureAwait(false);
            return Results.Ok(CreateRawConfigResponse(target.IsAdapter ? target.ReadRaw() : content, status));
        }
        catch (Exception ex)
        {
            return ApplyFailed(ex, true);
        }
    }

    private static object CreateRawConfigResponse(string content, string? applyStatus = null)
    {
        return new
        {
            content,
            revision = ComponentConfigFile.GetRevision(content),
            apply_status = applyStatus
        };
    }

    /// <summary>Reads and validates a raw config update; returns the error result instead when it is rejected.</summary>
    private static async Task<(RawConfigUpdateRequest? Request, IResult? Error)> ReadRawConfigRequestAsync(
        HttpContext context)
    {
        RawConfigUpdateRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<RawConfigUpdateRequest>(context.Request.Body,
                    JsonSerializerOptions.Web, context.RequestAborted)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return (null, Results.BadRequest(new { error = "invalid_json", message = "请求内容不是有效 JSON。" }));
        }

        if (request?.Content is null)
            return (null, Results.BadRequest(new { error = "invalid_request", message = "请求必须包含 content。" }));
        if (request.Content.Length > MaxRawConfigLength)
            return (null, Results.BadRequest(new { error = "config_too_large", message = "配置文件不能超过 1MB。" }));
        if (ComponentConfigFile.ValidateToml(request.Content) is { } invalid)
            return (null, Results.BadRequest(new { error = "invalid_toml", message = "TOML 格式错误: " + invalid }));
        return (request, null);
    }

    private sealed record RawConfigUpdateRequest(string? Content, string? Revision);
}
