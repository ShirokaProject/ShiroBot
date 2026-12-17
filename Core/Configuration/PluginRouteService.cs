using System.Text.Json;
using static ShiroBot.Configuration.ConfigPatchValues;

namespace ShiroBot.Configuration;

/// <summary>Plugin routing overrides live in the host TOML, separate from each plugin's own config.</summary>
internal sealed class PluginRouteService(ConfigManager configManager, PluginRouteConfig routePolicy)
{
    internal sealed record Patch(string? Mode, string[]? Groups, string? PrefixMode, string? CustomPrefix,
        bool HasPriority, int? Priority);

    public static Patch Parse(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("routes 必须是对象。");

        string? prefixMode = null;
        string? customPrefix = null;
        if (patch.TryGetProperty("custom_prefix", out var customPrefixSetting))
        {
            if (customPrefixSetting.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("routes.custom_prefix 必须是字符串；留空使用全局前缀。");
            customPrefix = customPrefixSetting.GetString()!;
        }

        if (patch.TryGetProperty("prefix_mode", out var prefixSetting))
        {
            if (prefixSetting.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("routes.prefix_mode 必须是字符串。");
            prefixMode = prefixSetting.GetString()?.Trim().ToLowerInvariant() switch
            {
                "default" => "default",
                "required" => "required",
                "disabled" => "disabled",
                _ => throw new InvalidOperationException("routes.prefix_mode 只能是 default、required 或 disabled。")
            };
        }

        var mode = TryGetString(patch, "mode", out var patchedMode) ? NormalizeMode(patchedMode) : null;
        var groups = TryGetIdArray(patch, "groups", out var patchedGroups) ? patchedGroups : null;
        var hasPriority = patch.TryGetProperty("priority", out var priority);
        int? priorityValue = null;
        if (hasPriority && priority.ValueKind != JsonValueKind.Null)
        {
            if (priority.ValueKind != JsonValueKind.Number || !priority.TryGetInt32(out var value))
                throw new InvalidOperationException("routes.priority 必须是整数或 null。");
            priorityValue = value;
        }

        return new Patch(mode, groups, prefixMode, customPrefix, hasPriority, priorityValue);
    }

    public void Apply(string pluginId, Patch patch)
    {
        using var fileLock = ConfigFileLock.Acquire(configManager.CoreConfigPath);
        var changes = new List<TomlChange>();
        var priorities = patch.HasPriority
            ? Override("priorities", routePolicy.Priorities, patch.Priority.GetValueOrDefault(), patch.Priority is null)
            : null;
        var modes = patch.PrefixMode is { } mode
            ? Override("prefix_modes", routePolicy.PrefixModes, mode, mode == "default")
            : null;
        var prefixes = patch.CustomPrefix is { } prefix
            ? Override("prefixes", routePolicy.Prefixes, prefix, string.IsNullOrWhiteSpace(prefix))
            : null;

        Dictionary<string, PluginRouteRuleConfig>? rules = null;
        if (patch.Mode is not null || patch.Groups is not null)
        {
            var current = routePolicy.Plugins.GetValueOrDefault(pluginId) ?? routePolicy.Default;
            rules = new Dictionary<string, PluginRouteRuleConfig>(routePolicy.Plugins, StringComparer.OrdinalIgnoreCase)
            {
                [pluginId] = new() { Mode = patch.Mode ?? current.Mode, Groups = patch.Groups ?? current.Groups }
            };
            changes.Add(new TomlChange("plugin_routes.plugins",
                rules.ToDictionary(pair => pair.Key, pair => new Dictionary<string, object?>
                {
                    ["mode"] = pair.Value.Mode,
                    ["groups"] = pair.Value.Groups
                }), TomlChangeKind.Replace));
        }

        if (changes.Count == 0) return;
        configManager.ApplyChanges(configManager.CoreConfigPath, changes);
        // Dispatchers read these dictionaries concurrently. Publish only after the whole file is saved.
        if (priorities is not null) routePolicy.Priorities = priorities;
        if (modes is not null) routePolicy.PrefixModes = modes;
        if (prefixes is not null) routePolicy.Prefixes = prefixes;
        if (rules is not null) routePolicy.Plugins = rules;

        Dictionary<string, T> Override<T>(string section, Dictionary<string, T> source, T value, bool remove)
        {
            var updated = new Dictionary<string, T>(source, StringComparer.OrdinalIgnoreCase);
            if (remove) updated.Remove(pluginId);
            else updated[pluginId] = value;
            // Plugin IDs are literal dictionary keys and can include dots and quotes.
            changes.Add(new TomlChange("plugin_routes." + section, updated, TomlChangeKind.Replace));
            return updated;
        }
    }

    public object Describe(string pluginId, int declaredPriority)
    {
        var configuredPriority = routePolicy.GetPriority(pluginId);
        var configured = routePolicy.Plugins.TryGetValue(pluginId, out var rule) &&
                         !string.Equals(rule.Mode, "default", StringComparison.OrdinalIgnoreCase);
        var effective = configured ? rule! : routePolicy.Default;
        return new
        {
            configured,
            mode = configured ? effective.Mode : "default",
            groups = configured ? effective.Groups : [],
            effective_mode = effective.Mode,
            effective_groups = effective.Groups,
            default_mode = routePolicy.Default.Mode,
            default_groups = routePolicy.Default.Groups,
            priority = configuredPriority ?? declaredPriority,
            priority_configured = configuredPriority is not null,
            declared_priority = declaredPriority,
            prefix_mode = routePolicy.GetPrefixMode(pluginId),
            custom_prefix = routePolicy.Prefixes.TryGetValue(pluginId, out var custom) ? custom : string.Empty,
            effective_prefix = routePolicy.GetMessagePrefix(pluginId),
            message_prefix = routePolicy.MessagePrefix,
            // Kept for older dashboards: a non-empty global prefix is now always required by default.
            default_require_prefix = !string.IsNullOrWhiteSpace(routePolicy.MessagePrefix),
            effective_require_prefix = !string.IsNullOrWhiteSpace(routePolicy.GetMessagePrefix(pluginId)) &&
                                       routePolicy.RequiresMessagePrefix(pluginId)
        };
    }

    internal static string NormalizeMode(string mode)
    {
        return mode.Trim().ToLowerInvariant() switch
        {
            "whitelist" => "whitelist",
            "blacklist" => "blacklist",
            "default" => "default",
            _ => throw new InvalidOperationException("routes.mode 只能是 default、whitelist 或 blacklist。")
        };
    }

}
