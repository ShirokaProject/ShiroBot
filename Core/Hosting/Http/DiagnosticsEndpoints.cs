using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Logging;
using ShiroBot.SDK.Models;

namespace ShiroBot.Hosting.Http;

internal sealed class DiagnosticsEndpoints(
    BotContext botContext,
    HostEventDispatcher eventDispatcher,
    HostLogHub logHub) : IHostApiEndpoints
{
    public void Map(RouteGroupBuilder api)
    {
        MapLogs(api);
        MapDirectory(api);
        MapDebug(api.MapGroup("/debug"));
    }

    private void MapLogs(RouteGroupBuilder api)
    {
        api.MapGet("/logs/sources", () => Results.Ok(logHub.GetSources()));
        api.MapGet("/logs/runs", () => Results.Ok(logHub.GetRuns()));
        api.MapGet("/logs/runs/{runId}", (string runId, HttpContext context) =>
        {
            if (!LocalLogStore.IsSafeRunId(runId))
                return Results.BadRequest(new ApiError("invalid_run_id", "无效的日志运行 ID。"));
            var source = context.Request.Query.TryGetValue("source", out var sourceValues)
                ? sourceValues.ToString()
                : "all";
            var limit = context.Request.Query.TryGetValue("limit", out var limitValues) &&
                        int.TryParse(limitValues.ToString(), out var parsedLimit)
                ? parsedLimit
                : HostLogHub.MaxAllHistory;
            var entries = logHub.GetRunEntries(runId, source, limit);
            if (entries is null)
                return Results.NotFound(new ApiError("run_not_found", "未找到对应的运行日志。"));
            return Results.Ok(new { id = runId, source, data = entries });
        });
        api.MapDelete("/logs/runs/{runId}", (string runId) =>
        {
            return logHub.DeleteRun(runId) switch
            {
                LocalLogStore.DeleteRunResult.Deleted => Results.Ok(new { ok = true, id = runId }),
                LocalLogStore.DeleteRunResult.Invalid => Results.BadRequest(new ApiError("invalid_run_id", "无效的日志运行 ID。")),
                LocalLogStore.DeleteRunResult.Active => Results.Conflict(new ApiError("run_active", "当前正在写入的 latest.jsonl 不能删除。")),
                _ => Results.NotFound(new ApiError("run_not_found", "未找到对应的运行日志。"))
            };
        });
        api.MapGet("/runtime/logs", (HttpContext context) =>
        {
            var source = context.Request.Query.TryGetValue("source", out var sourceValues)
                ? sourceValues.ToString()
                : "all";
            var limit = context.Request.Query.TryGetValue("limit", out var limitValues) &&
                        int.TryParse(limitValues.ToString(), out var parsedLimit)
                ? parsedLimit
                : HostLogHub.MaxAllHistory;
            var date = DateTime.Now.Date;
            if (context.Request.Query.TryGetValue("date", out var dateValues) &&
                !DateTime.TryParseExact(dateValues.ToString(), "yyyy-MM-dd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out date))
                return Results.BadRequest(new ApiError("invalid_date", "日期格式必须是 YYYY-MM-DD。"));

            var entries = logHub.GetDateEntries(date, source, limit);
            var logs = entries.Select((entry, index) => new
            {
                id = index + 1,
                kind = entry.Source.Equals("system", StringComparison.OrdinalIgnoreCase) ? "system" : "plugin",
                level = entry.Level switch
                {
                    "log" => "LOG",
                    "warning" => "WARN",
                    "error" => "ERROR",
                    "success" => "SUCCESS",
                    _ => "INFO"
                },
                date = entry.Time.Length >= 10 ? entry.Time[..10] : date.ToString("yyyy-MM-dd"),
                time = entry.Time.Length >= 19 ? entry.Time[11..19] : entry.Time,
                source = entry.Source,
                message = entry.Message,
                raw = $"[{entry.Time}] [{entry.Source}] {entry.Message}",
                traceId = "-"
            });
            return Results.Ok(new { logs });
        });
        api.MapGet("/logs/stream", async context =>
        {
            var source = context.Request.Query.TryGetValue("source", out var sourceValues)
                ? sourceValues.ToString()
                : "all";
            var tail = 100;
            if (context.Request.Query.TryGetValue("tail", out var tailValues))
            {
                var rawTail = tailValues.ToString().Trim();
                if (string.Equals(rawTail, "all", StringComparison.OrdinalIgnoreCase))
                    tail = HostLogHub.AllHistory;
                else if (int.TryParse(rawTail, out var parsedTail))
                    tail = parsedTail;
            }
            var scope = context.Request.Query.TryGetValue("scope", out var scopeValues)
                ? scopeValues.ToString().Trim()
                : "run";
            var currentRunOnly = !string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);

            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache, no-transform";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            try
            {
                await logHub.StreamAsync(context.Response.Body, source, tail, context.RequestAborted, currentRunOnly)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or OperationCanceledException)
            {
                context.Abort(); // Slow/disconnected clients reconnect and receive a fresh bounded history.
            }
        });
    }

    private void MapDirectory(RouteGroupBuilder api)
    {
        var directory = new ContactDirectory(botContext);

        api.MapGet("/directory/{kind}", async (string kind, HttpContext context) =>
        {
            DirectoryKind? parsed = kind.ToLowerInvariant() switch
            {
                "users" => DirectoryKind.Users,
                "groups" => DirectoryKind.Groups,
                _ => null
            };
            if (parsed is not { } directoryKind)
                return Results.NotFound(new { error = "directory_not_found", message = "目录只支持 users 或 groups。" });

            var refresh = context.Request.Query.TryGetValue("refresh", out var value) && value == "1";
            var listing = await directory.GetAsync(directoryKind, refresh, context.RequestAborted)
                .ConfigureAwait(false);
            return Results.Ok(new
            {
                entries = listing.Entries.Select(entry => new
                {
                    instance = entry.Instance,
                    instance_name = entry.InstanceName,
                    id = entry.Id,
                    name = entry.Name
                }),
                unavailable = listing.Unavailable.Select(gap => new
                {
                    instance = gap.Instance,
                    instance_name = gap.InstanceName,
                    reason = gap.Reason
                })
            });
        });
    }

    private void MapDebug(RouteGroupBuilder debug)
    {
        // 适配器信息:平台 + 登录账号
        debug.MapGet("/self", async () =>
        {
            var self = await botContext.User.GetSelfAsync().ConfigureAwait(false);
            return Results.Ok(new
            {
                platform = botContext.Platform,
                id = self.Id,
                name = self.Name
            });
        });

        // 群/频道列表
        debug.MapGet("/channels", async () =>
        {
            var channels = await botContext.Channel.GetChannelsAsync().ConfigureAwait(false);
            return Results.Ok(channels.Select(channel => new
            {
                id = channel.Id,
                type = channel.Type.ToString(),
                name = channel.Name
            }));
        });

        // 发送消息:{ "channel_id": "...", "channel_type": "group|direct", "text": "..." }
        debug.MapPost("/send", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body).ConfigureAwait(false);
            var root = document.RootElement;

            var channelId = root.TryGetProperty("channel_id", out var idProperty) ? idProperty.GetString() : null;
            var text = root.TryGetProperty("text", out var textProperty) ? textProperty.GetString() : null;
            if (string.IsNullOrWhiteSpace(channelId) || string.IsNullOrEmpty(text))
                return Results.BadRequest(new ApiError("invalid_request", "channel_id 和 text 必填。"));

            var channelType = root.TryGetProperty("channel_type", out var typeProperty)
                ? typeProperty.GetString()
                : "group";

            try
            {
                var sent = string.Equals(channelType, "direct", StringComparison.OrdinalIgnoreCase)
                    ? await botContext.Message.SendDirectMessageAsync(channelId, text).ConfigureAwait(false)
                    : await botContext.Message.SendGroupMessageAsync(channelId, text).ConfigureAwait(false);

                return Results.Ok(new { ok = true, message_id = sent.MessageId, timestamp = sent.Timestamp });
            }
            catch (Exception ex)
            {
                return Results.Json(
                    new ApiError("send_failed", $"{ex.GetType().Name}: {ex.Message}"),
                    statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // 注入模拟消息事件到插件管线:{ "channel_id": "...", "user_id": "...", "text": "...", "direct": false }
        debug.MapPost("/inject", async (HttpContext context) =>
        {
            using var document = await JsonDocument.ParseAsync(context.Request.Body).ConfigureAwait(false);
            var root = document.RootElement;

            var text = root.TryGetProperty("text", out var textProperty) ? textProperty.GetString() : null;
            if (string.IsNullOrEmpty(text)) return Results.BadRequest(new ApiError("invalid_request", "text 必填。"));

            var userId = root.TryGetProperty("user_id", out var userProperty)
                ? userProperty.GetString() ?? "10000"
                : "10000";
            var channelId = root.TryGetProperty("channel_id", out var channelProperty)
                ? channelProperty.GetString() ?? "10000"
                : "10000";
            var direct = root.TryGetProperty("direct", out var directProperty) && directProperty.GetBoolean();

            var message = new MessageEvent
            {
                Platform = botContext.Platform,
                SelfId = null,
                MessageId = Random.Shared.NextInt64(100000, 999999).ToString(),
                Channel = direct
                    ? Channel.Direct(userId)
                    : new Channel(channelId, ChannelType.Group) { Name = "debug", GuildId = channelId },
                Sender = new User(userId) { Name = "DebugUser" },
                Member = direct ? null : new Member(new User(userId) { Name = "DebugUser" }),
                Segments = [new TextSegment(text)],
                Timestamp = DateTimeOffset.UtcNow
            };

            await eventDispatcher.PublishAsync(message).ConfigureAwait(false);
            return Results.Ok(new { ok = true, injected_message_id = message.MessageId });
        });
    }
}
