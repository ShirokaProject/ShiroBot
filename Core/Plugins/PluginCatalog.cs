using System.Text.Json.Serialization;
using ShiroBot.Components.Updates;
using ShiroBot.Plugins.Marketplace;
using ShiroBot.SDK.Core;
using static ShiroBot.Update.PluginUpdateService;

namespace ShiroBot.Plugins;

/// <summary>One view of running, disabled and installed plugins for both the console and the Dashboard.</summary>
internal static class PluginCatalog
{
    internal static LoadedPluginHandle? FindLoadedPlugin(PluginManager pluginManager, string id)
    {
        return pluginManager.GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
            string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(plugin.DisplayName, id, StringComparison.OrdinalIgnoreCase));
    }

    internal sealed record Entry(string Id, string AssemblyPath, string Version, int DeclaredPriority);

    public static Entry? FindEntry(PluginManager pluginManager, string id)
    {
        var loaded = FindLoadedPlugin(pluginManager, id);
        if (loaded is not null)
            return new Entry(loaded.Name, loaded.AssemblyPath, loaded.Version, loaded.DeclaredPriority);

        var path = pluginManager.ResolveFirstPluginLoadCandidate(id) ?? FindDisabledPluginFile(pluginManager, id);
        if (path is null) return null;
        var info = IsDisabledPath(path)
            ? TryProbeDisabledPluginInfo(pluginManager, path)
            : pluginManager.TryProbePluginInfoFile(path);
        return new Entry(info?.Id ?? id, path, info?.Version ?? string.Empty,
            info?.Priority ?? BotPluginAttribute.DefaultPriority);
    }

    public static PluginListItem[] GetPluginListItems(PluginManager pluginManager)
    {
        var enabledPlugins = pluginManager.GetLoadedPluginSnapshot()
            .Select(plugin => new PluginListItem(
                plugin.Name,
                plugin.DisplayName,
                plugin.Version,
                true,
                string.IsNullOrWhiteSpace(plugin.Author) ? "Unknown" : plugin.Author,
                plugin.GithubRepo,
                plugin.Description ?? string.Empty,
                plugin.Category.ToString(),
                "enabled",
                Priority: plugin.Priority))
            .ToArray();

        var enabledIds = enabledPlugins.Select(plugin => plugin.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var disabledPlugins = EnumerateDisabledPlugins(pluginManager)
            .Where(plugin => !enabledIds.Contains(plugin.Id))
            .ToArray();
        var listedIds = enabledIds.Concat(disabledPlugins.Select(plugin => plugin.Id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unloadedPlugins = EnumerateUnloadedPlugins(pluginManager)
            .Where(plugin => !listedIds.Contains(plugin.Id))
            .ToArray();

        return [.. enabledPlugins.Concat(disabledPlugins).Concat(unloadedPlugins)];
    }

    internal static PluginListItem? FindPluginListItem(PluginManager pluginManager, string id)
    {
        return GetPluginListItems(pluginManager).FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<PluginListItem> EnumerateDisabledPlugins(PluginManager pluginManager)
    {
        var pluginRootPath = pluginManager.PluginRootPath;
        var pluginRoot = Path.GetFullPath(pluginRootPath);
        if (!Directory.Exists(pluginRoot)) yield break;

        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        foreach (var path in Directory.EnumerateFiles(pluginRoot, "*.dll.disable", SearchOption.AllDirectories)
                     .Where(path => !StagedComponentUpdates.IsStagingPath(pluginRoot, path) &&
                                    !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, path))
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var info = TryProbeDisabledPluginInfo(pluginManager, path);
            if (info is not null)
            {
                yield return new PluginListItem(
                    info.Id,
                    info.Name,
                    info.Version,
                    false,
                    string.IsNullOrWhiteSpace(info.Author) ? "Unknown" : info.Author,
                    info.GithubRepo,
                    info.Description ?? string.Empty,
                    info.Category.ToString());
                continue;
            }

            var enabledFileName = Path.GetFileNameWithoutExtension(path);
            var id = Path.GetFileNameWithoutExtension(enabledFileName);
            if (id.StartsWith("ShiroBot.", StringComparison.OrdinalIgnoreCase)) id = id["ShiroBot.".Length..];
            if (string.IsNullOrWhiteSpace(id)) continue;

            yield return new PluginListItem(
                id,
                id,
                string.Empty,
                false,
                "Unknown",
                null,
                string.Empty,
                "Other");
        }
    }

    private static IEnumerable<PluginListItem> EnumerateUnloadedPlugins(PluginManager pluginManager)
    {
        var pluginRootPath = pluginManager.PluginRootPath;
        var pluginRoot = Path.GetFullPath(pluginRootPath);
        if (!Directory.Exists(pluginRoot)) yield break;

        // Probe through the manager's file-version cache below. The default enumerator
        // probes DLLs itself, bypassing that cache on every Dashboard refresh.
        foreach (var path in PluginManager.EnumeratePluginEntryAssemblies(pluginRoot, false))
        {
            var info = pluginManager.TryProbePluginInfoFile(path);
            if (info is null) continue;

            yield return new PluginListItem(
                info.Id,
                info.Name,
                info.Version,
                false,
                string.IsNullOrWhiteSpace(info.Author) ? "Unknown" : info.Author,
                info.GithubRepo,
                info.Description ?? string.Empty,
                info.Category.ToString(),
                pluginManager.GetPluginLoadError(info.Id) is not null ? "error" : "disabled",
                pluginManager.GetPluginLoadError(info.Id));
        }
    }

    /// <summary>Installed plugins, loaded or not, for marking market entries; the console uses it too.</summary>
    internal static IReadOnlyCollection<MarketplaceInstalledPlugin> GetMarketplaceInstalledPlugins(
        PluginManager pluginManager)
    {
        var plugins = pluginManager.GetLoadedPluginSnapshot()
            .Select(plugin => new MarketplaceInstalledPlugin(plugin.Name, plugin.GithubRepo, plugin.Version, true))
            .Concat(EnumerateDisabledPlugins(pluginManager)
                .Select(plugin => new MarketplaceInstalledPlugin(plugin.Id, plugin.Repo, plugin.Version, false)))
            .Concat(EnumerateUnloadedPlugins(pluginManager)
                .Select(plugin => new MarketplaceInstalledPlugin(plugin.Id, plugin.Repo, plugin.Version, false)));

        return
        [
            .. plugins
                .GroupBy(plugin => plugin.Id, StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
        ];
    }
}

internal sealed record PluginListItem(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")]
    string Version,
    [property: JsonPropertyName("enable")] bool Enable,
    [property: JsonPropertyName("author")] string Author,
    [property: JsonPropertyName("repo")] string? Repo,
    [property: JsonPropertyName("description")]
    string Description,
    [property: JsonPropertyName("category")]
    string Category,
    [property: JsonPropertyName("status")] string Status = "disabled",
    [property: JsonPropertyName("errorMessage")]
    string? ErrorMessage = null,
    [property: JsonPropertyName("priority")]
    int? Priority = null);
