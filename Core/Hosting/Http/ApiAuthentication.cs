using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Options;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using ShiroBot.Configuration;

namespace ShiroBot.Hosting.Http;

internal sealed record ApiError(
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")]
    string Message);

internal static class ApiAuthentication
{
    public static void RequireApiKey(this RouteGroupBuilder api, IOptions<ApiHostConfig> options,
        ApiAccessGuard? accessGuard)
    {
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var client = accessGuard?.ResolveClientAddress(http);
            if (client is not null && accessGuard!.GetBanEnd(client) is { } until)
                return Results.Json(new ApiError("banned",
                        $"API 密钥错误次数过多，此地址已被暂时禁止访问，{until.ToLocalTime():yyyy-MM-dd HH:mm} 后解除。"),
                    statusCode: StatusCodes.Status403Forbidden);

            var key = CheckApiKey(http, options.Value);
            var userAgent = http.Request.Headers.UserAgent.ToString();
            if (key != ApiKeyCheck.Valid)
            {
                // A request without a key is not a guess at it, so only a wrong key counts towards a ban.
                if (key == ApiKeyCheck.Wrong && client is not null) accessGuard!.RecordFailure(client, userAgent);
                return Results.Json(new ApiError("unauthorized", "Missing or invalid API key."),
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            if (client is not null)
            {
                var identity = new ApiClientIdentity(
                    ReadDeviceToken(http),
                    ReadHeaderToken(http, ApiAccessGuard.ClientFingerprintHeader));
                var signIn = accessGuard!.RecordSuccess(client, userAgent, identity);
                if (signIn.IssuedDeviceToken is { Length: > 0 } issued)
                    http.Response.Headers[ApiAccessGuard.DeviceTokenHeader] = issued;
            }
            return await next(context).ConfigureAwait(false);
        });
    }

    private static string? ReadDeviceToken(HttpContext context)
    {
        var header = ReadHeaderToken(context, ApiAccessGuard.DeviceTokenHeader);
        if (header is not null) return header;
        return context.Request.Query.TryGetValue(ApiAccessGuard.DeviceTokenQueryParam, out var query)
            ? query.ToString().Trim() is { Length: > 0 } value ? value : null
            : null;
    }

    private static string? ReadHeaderToken(HttpContext context, string headerName)
    {
        return context.Request.Headers.TryGetValue(headerName, out var header) &&
               header.ToString().Trim() is { Length: > 0 } value
            ? value
            : null;
    }

    private enum ApiKeyCheck
    {
        Missing,
        Wrong,
        Valid
    }

    public static bool IsAuthorized(HttpContext context, ApiHostConfig config)
    {
        return CheckApiKey(context, config) == ApiKeyCheck.Valid;
    }

    private static ApiKeyCheck CheckApiKey(HttpContext context, ApiHostConfig config)
    {
        var expected = config.Token;
        if (string.IsNullOrWhiteSpace(expected)) return ApiKeyCheck.Missing;

        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var queryKey = context.Request.Query.TryGetValue("access_token", out var accessToken)
                ? accessToken.ToString()
                : context.Request.Query.TryGetValue("api_key", out var apiKey)
                    ? apiKey.ToString()
                    : context.Request.Query.TryGetValue("token", out var token)
                        ? token.ToString()
                        : string.Empty;

            if (string.IsNullOrWhiteSpace(queryKey)) return ApiKeyCheck.Missing;
            return FixedTimeEquals(queryKey, expected) ? ApiKeyCheck.Valid : ApiKeyCheck.Wrong;
        }

        var provided = authorization["Bearer ".Length..].Trim();
        if (provided.Length == 0) return ApiKeyCheck.Missing;
        return FixedTimeEquals(provided, expected) ? ApiKeyCheck.Valid : ApiKeyCheck.Wrong;
    }

    public static bool IsBearerAuthorized(HttpContext context, ApiHostConfig config)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        if (!authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;

        var provided = authorization["Bearer ".Length..].Trim();
        return !string.IsNullOrWhiteSpace(config.Token) && FixedTimeEquals(provided, config.Token);
    }

    private static bool FixedTimeEquals(string provided, string expected)
    {
        if (provided.Length != expected.Length) return false;

        var diff = 0;
        for (var i = 0; i < provided.Length; i++) diff |= provided[i] ^ expected[i];

        return diff == 0;
    }

}
