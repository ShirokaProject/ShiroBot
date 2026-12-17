using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using ShiroBot.Configuration;

namespace ShiroBot.Hosting.Http;

internal sealed class CoreConfigEndpoints(IOptions<ApiHostConfig> options, CoreConfigService settings) : IHostApiEndpoints
{
    private static readonly JsonSerializerOptions CoreConfigJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public void Map(RouteGroupBuilder api)
    {
        var config = options.Value;

        api.MapGet("/config",
            async () => Results.Ok(
                CreateConfigResponse(await settings.LoadAsync().ConfigureAwait(false))));
        api.MapPatch("/config", async (HttpContext context) =>
        {
            JsonDocument document;
            try
            {
                document = await JsonDocument
                    .ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted)
                    .ConfigureAwait(false);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { ok = false, message = "配置格式不是有效 JSON", msg = "配置格式不是有效 JSON" });
            }

            using (document)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return Results.BadRequest(new { ok = false, message = "配置更新内容必须是对象", msg = "配置更新内容必须是对象" });

                try
                {
                    if (!document.RootElement.TryGetProperty("config", out var configPatch) ||
                        configPatch.ValueKind != JsonValueKind.Object)
                        return Results.BadRequest(new
                            { ok = false, message = "请求必须包含 config 对象。", msg = "请求必须包含 config 对象。" });

                    settings.ApplyPatch(configPatch, config);
                    return Results.Ok(new
                    {
                        ok = true,
                        msg = "配置更新成功",
                        schema = CoreConfigService.GetSchema()
                    });
                }
                catch (InvalidOperationException ex)
                {
                    return Results.BadRequest(new { ok = false, message = ex.Message, msg = ex.Message });
                }
            }
        });
    }

    private static object CreateConfigResponse(CoreConfig config)
    {
        return new
        {
            schema = CoreConfigService.GetSchema(),
            config = JsonSerializer.SerializeToElement(config, CoreConfigJsonOptions)
        };
    }
}
