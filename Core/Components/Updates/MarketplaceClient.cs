namespace ShiroBot.Components.Updates;

/// <summary>Fetches the two generated catalogs from the awesome-shirobot distribution branch.</summary>
internal sealed class MarketplaceClient(HttpClient client)
{
    public static MarketplaceClient Shared { get; } = new(new HttpClient { Timeout = TimeSpan.FromSeconds(20) });

    public async Task<string> GetAsync(string url, bool forceRefresh, CancellationToken cancellationToken)
    {
        // The branch URL can still be cached at the CDN just after the distribution commit changes.
        using var request = new HttpRequestMessage(HttpMethod.Get,
            forceRefresh ? $"{url}?refresh={Guid.NewGuid():N}" : url);
        if (forceRefresh) request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }
}
