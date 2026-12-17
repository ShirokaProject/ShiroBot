using ShiroBot.SDK.Config;

namespace ShiroBot.Configuration;

public class PluginRouteConfig
{
    [ConfigField("群聊和私聊命令的触发前缀，区分大小写；可设置多个，带上任意一个即可触发；留空不限制。设置后，精确／前缀命令路由要求带前缀，带前缀的消息去掉前缀后交给插件；@ 机器人、整条消息监听和自定义判断（如链接解析）不要求前缀，但带前缀时收到的也是去掉前缀后的内容。插件单独设为“要求前缀”后，没带前缀的消息一律不交给它。", Label = "消息触发前缀", Type = "prefixes", Default = "",
        Order = 11)]
    public string MessagePrefix { get; set; } = string.Empty;

    [ConfigField("未单独配置路由的插件使用此规则。", Label = "默认插件路由", Type = "section", Order = 30)]
    public PluginRouteRuleConfig Default { get; set; } = new();

    public Dictionary<string, PluginRouteRuleConfig> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Owner overrides of the dispatch priority plugins declare in their attribute, by plugin ID.</summary>
    public Dictionary<string, int> Priorities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> PrefixModes
    {
        get;
        set => field = new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);

    public Dictionary<string, string> Prefixes
    {
        get;
        set => field = new Dictionary<string, string>(value, StringComparer.OrdinalIgnoreCase);
    } = new(StringComparer.OrdinalIgnoreCase);

    public string GetMessagePrefix(string pluginName)
    {
        return GetPrefixMode(pluginName) == "required" && Prefixes.TryGetValue(pluginName, out var prefix) &&
               !string.IsNullOrWhiteSpace(prefix)
            ? prefix
            : MessagePrefix;
    }

    /// <summary>The prefixes that trigger <paramref name="pluginName" />, longest first so "!!" wins over "!".</summary>
    public IReadOnlyList<string> GetPluginPrefixes(string pluginName)
    {
        return ParsePrefixes(GetMessagePrefix(pluginName));
    }

    /// <summary>Splits a prefix setting into its prefixes: separated by whitespace, duplicates dropped, longest first.</summary>
    public static string[] ParsePrefixes(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? []
            :
            [
                .. value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal)
                    .OrderByDescending(prefix => prefix.Length)
            ];
    }

    public string GetPrefixMode(string pluginName)
    {
        // Validate runtime values from external plugins or deserialized configuration, regardless of nullable annotations.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        return PrefixModes.TryGetValue(pluginName, out var mode)
            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            ? mode?.Trim().ToLowerInvariant() switch
            {
                "required" => "required",
                "disabled" => "disabled",
                _ => "default"
            }
            : "default";
    }

    public int? GetPriority(string pluginName)
    {
        return Priorities.TryGetValue(pluginName, out var priority) ? priority : null;
    }

    public bool RequiresMessagePrefix(string pluginName)
    {
        return GetPrefixMode(pluginName) switch
        {
            "required" => true,
            "disabled" => false,
            _ => !string.IsNullOrWhiteSpace(MessagePrefix)
        };
    }

    public bool HasMessagePrefixRequirements()
    {
        if (!string.IsNullOrWhiteSpace(MessagePrefix)) return true;
        return PrefixModes.Any(entry =>
            GetPrefixMode(entry.Key) == "required" && !string.IsNullOrWhiteSpace(GetMessagePrefix(entry.Key)));
    }

    public IEnumerable<string> GetMessagePrefixes()
    {
        foreach (var prefix in ParsePrefixes(MessagePrefix)) yield return prefix;
        // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var entry in PrefixModes)
            if (GetPrefixMode(entry.Key) == "required" && Prefixes.TryGetValue(entry.Key, out var custom))
                foreach (var prefix in ParsePrefixes(custom))
                    yield return prefix;
    }

    public bool AllowsGroup(string pluginName, string groupId)
    {
        var plugins = Plugins;
        return !plugins.TryGetValue(pluginName, out var rule) ||
               string.Equals(rule.Mode, "default", StringComparison.OrdinalIgnoreCase)
            ? Default.IsMatch(groupId)
            : rule.IsMatch(groupId);
    }

    /// <summary>
    ///     把 <paramref name="other" /> 的内容原子地拷贝进当前实例，使得已经引用本实例的代码无需替换引用即可看到新规则。
    /// </summary>
    public void CopyFrom(PluginRouteConfig other)
    {
        ArgumentNullException.ThrowIfNull(other);
        MessagePrefix = other.MessagePrefix;
        Default = other.Default;
        Plugins = new Dictionary<string, PluginRouteRuleConfig>(
            other.Plugins,
            StringComparer.OrdinalIgnoreCase);
        Priorities = new Dictionary<string, int>(other.Priorities, StringComparer.OrdinalIgnoreCase);
        PrefixModes = new Dictionary<string, string>(other.PrefixModes, StringComparer.OrdinalIgnoreCase);
        Prefixes = new Dictionary<string, string>(other.Prefixes, StringComparer.OrdinalIgnoreCase);
    }
}

public class PluginRouteRuleConfig
{
    [ConfigField("blacklist：除列表中的群外全部允许；whitelist：仅允许列表中的群。", Label = "默认路由模式", Options = ["blacklist", "whitelist"],
        Order = 30)]
    public string Mode { get; init; } = "whitelist";

    [ConfigField("默认路由使用的群 ID 列表；黑名单为空时允许所有群，白名单为空时不允许任何群。", Label = "默认路由群组", Type = "groups", Order = 40)]
    public string[] Groups { get; init; } = [];

    public bool IsMatch(string groupId)
    {
        var contains = Groups.Contains(groupId);
        return NormalizeMode(Mode) switch
        {
            "blacklist" => !contains,
            _ => contains
        };
    }

    private static string NormalizeMode(string? mode)
    {
        return string.IsNullOrEmpty(mode) ? "whitelist" : mode.ToLowerInvariant();
    }
}
