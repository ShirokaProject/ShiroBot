using System.Text;
using System.Text.Json.Nodes;
using ShiroBot.Adapters;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Marketplace;
using ShiroBot.Update;

namespace ShiroBot.Hosting.Commands;

/// <summary>Both completion menus read the latest cached market lists without waiting on the network.</summary>
internal sealed class CommandMarkets(PluginManager pluginManager, AdapterPackageManager adapterPackages,
    PluginMarketplaceCache pluginMarket, AdapterMarketplaceCache adapterMarket)
{
    private volatile JsonArray? _adapterMarket;

    // Market lists for completion, fetched in the background so typing never waits on the network.
    private volatile JsonArray? _pluginMarket;

    public IEnumerable<JsonObject> Plugins => _pluginMarket?.OfType<JsonObject>() ?? [];
    public IEnumerable<JsonObject> Adapters => _adapterMarket?.OfType<JsonObject>() ?? [];

    public async Task<string> BuildPluginMarketTextAsync()
    {
        var plugins = await LoadPluginMarketAsync().ConfigureAwait(false);
        return BuildMarketText("插件市场", plugins, entry => entry["installed"]?["version"]?.GetValue<string>(),
            "plugin install <ID>");
    }

    public async Task<string> BuildAdapterMarketTextAsync()
    {
        var adapters = await LoadAdapterMarketAsync().ConfigureAwait(false);
        return BuildMarketText("适配器市场", adapters, entry => InstalledAdapterVersion(entry["id"]?.GetValue<string>()),
            "adapter install <ID>");
    }

    private static string BuildMarketText(string title, JsonArray entries, Func<JsonObject, string?> installedVersion,
        string installHint)
    {
        var listed = entries.OfType<JsonObject>().Where(entry => entry["id"] is not null).ToArray();
        if (listed.Length == 0) return title + "暂时不可用或为空。";

        var width = listed.Max(entry => entry["id"]!.GetValue<string>().Length) + 2;
        var text = new StringBuilder().AppendLine(title).AppendLine(new string('-', 24));
        foreach (var entry in listed)
            text.Append("  ").Append(entry["id"]!.GetValue<string>().PadRight(width))
                .Append(MarketState(entry, installedVersion(entry))).Append("  ")
                .AppendLine(entry["description"]?.GetValue<string>() ?? entry["name"]?.GetValue<string>());
        return text.Append("安装: ").Append(installHint).ToString();
    }

    /// <summary>The latest version, and whether the installed one is current or can be updated.</summary>
    public static string MarketState(JsonObject entry, string? installedVersion)
    {
        var latest = entry["release"]?["version"]?.GetValue<string>();
        if (installedVersion is null) return latest is null ? "无发布" : "v" + latest;
        return latest is not null && Updater.IsNewerVersion(latest, installedVersion)
            ? $"v{installedVersion} → v{latest} 可更新"
            : $"v{installedVersion} 已安装";
    }

    public static JsonObject? FindMarketEntry(JsonArray entries, string id)
    {
        return entries.OfType<JsonObject>().FirstOrDefault(entry =>
            string.Equals(entry["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase));
    }

    public string? InstalledAdapterVersion(string? id)
    {
        return id is null ? null : adapterPackages.Get(id)?.Version;
    }

    /// <param name="forceRefresh">Skip the market's 24-hour cache, as plugin refresh does.</param>
    public async Task<JsonArray> LoadPluginMarketAsync(bool forceRefresh = false)
    {
        var marketplace = await pluginMarket.GetAsync(
                PluginCatalog.GetMarketplaceInstalledPlugins(pluginManager), CancellationToken.None, forceRefresh)
            .ConfigureAwait(false);
        return _pluginMarket = marketplace["plugins"] as JsonArray ?? [];
    }

    public async Task<JsonArray> LoadAdapterMarketAsync(bool forceRefresh = false)
    {
        return _adapterMarket = await adapterMarket.GetAsync(CancellationToken.None, forceRefresh).ConfigureAwait(false);
    }

    /// <summary>Fills the market lists completion offers; a market that cannot be reached just offers nothing.</summary>
    public void RefreshInBackground()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await LoadPluginMarketAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }

            try
            {
                await LoadAdapterMarketAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        });
    }
}
