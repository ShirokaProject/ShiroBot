using System.Text.Json;
using System.Text.Json.Nodes;
using ShiroBot.Components.Updates;

namespace ShiroBot.Adapters;

internal sealed class AdapterMarketplaceCache(MarketplaceClient client)
{
    internal static readonly string MarketplaceUrl =
        "https://raw.githubusercontent.com/ShirokaProject/awesome-shirobot/automation/refresh-marketplace/dist/adapters.v1.json";

    /// <summary>Same lifetime as the plugin market: opening the adapters page reuses it, 检查更新 skips it.</summary>
    private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private JsonObject? _cache;
    private DateTimeOffset _cachedAt;

    /// <param name="forceRefresh">Fetch a fresh catalog or report the failure instead of serving old data.</param>
    public async Task<JsonArray> GetAsync(CancellationToken cancellationToken, bool forceRefresh = false) =>
        (await GetCatalogAsync(cancellationToken, forceRefresh).ConfigureAwait(false))["adapters"]!.AsArray();

    public async Task<JsonObject> GetCatalogAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        if (!forceRefresh && TryGetFresh() is { } fresh) return fresh;

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && TryGetFresh() is { } cached) return cached;
            try
            {
                var json = await client.GetAsync(MarketplaceUrl, forceRefresh, cancellationToken).ConfigureAwait(false);
                if (JsonNode.Parse(json) is not JsonObject document || document["adapters"] is not JsonArray)
                    throw new JsonException("适配器市场响应缺少 adapters 数组。");
                _cache = document;
                _cachedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                if (forceRefresh) throw new InvalidOperationException("刷新适配器市场失败: " + ex.Message, ex);
                // Keep the last catalog that loaded rather than showing an empty market.
                if (_cache is null) return new JsonObject { ["adapters"] = new JsonArray() };
            }

            return (JsonObject)_cache.DeepClone();
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private JsonObject? TryGetFresh()
    {
        var cache = _cache;
        return cache is not null && DateTimeOffset.UtcNow - _cachedAt < CacheDuration
            ? (JsonObject)cache.DeepClone()
            : null;
    }
}
