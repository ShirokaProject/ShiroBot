using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ShiroBot.Hosting.Context;

namespace ShiroBot.Hosting.Http;

internal sealed partial class HostHttpServer
{
    /// <summary>
    ///     Owner notification test and API key bans. Registered by the host only, since both need its notifier and
    ///     access guard; hosts built for tests leave them out.
    /// </summary>
    internal sealed class SecurityEndpoints(OwnerNotifier notifier, ApiAccessGuard accessGuard) : IHostApiEndpoints
    {
        public void Map(RouteGroupBuilder api)
        {
            api.MapPost("/notifications/test", async (HttpContext context) =>
            {
                var result = await notifier.SendTestAsync(context.RequestAborted).ConfigureAwait(false);
                var message = result.Problem ?? (result.Failures.Count == 0
                    ? $"测试通知已发送给 {result.Sent} 位 Owner。"
                    : $"测试通知已发送给 {result.Sent} 位 Owner，{result.Failures.Count} 位没有送达。");
                return Results.Ok(new
                {
                    ok = result.Problem is null && result.Sent > 0,
                    sent = result.Sent,
                    failures = result.Failures,
                    message
                });
            });

            api.MapGet("/security/bans", () => Results.Ok(new
            {
                bans = accessGuard.GetBans().Select(ban => new
                {
                    address = ban.Address.ToString(),
                    until = ban.Until
                })
            }));

            api.MapDelete("/security/bans", (string? address) =>
            {
                IPAddress? target = null;
                if (!string.IsNullOrWhiteSpace(address) && !IPAddress.TryParse(address.Trim(), out target))
                    return Results.BadRequest(new ApiError("invalid_address", $"不是有效的 IP 地址: {address}"));
                var lifted = accessGuard.Unban(target);
                return Results.Ok(new { ok = true, lifted, message = $"已解除 {lifted} 个封禁。" });
            });
        }
    }
}
