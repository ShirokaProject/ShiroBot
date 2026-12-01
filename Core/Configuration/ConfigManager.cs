using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.Terminal;
using ShiroBot.Update;
using Tomlyn;
using Tomlyn.Parsing;
using Tomlyn.Serialization;
using Tomlyn.Syntax;

namespace ShiroBot.Configuration;

//总配置类
[ConfigModel]
public class CoreConfig
{
    /// <summary>并行加载的 Adapter 名称或 DLL 路径。</summary>
    [ConfigField("适配器包总开关：列出的包 ID 才允许启动，空列表全部关闭；也可填写开发用独立 DLL 路径。Dashboard 适配器页开关保存到此列表。", Label = "启用的适配器包",
        Type = "array", Default = "[]", Group = "runtime", GroupLabel = "运行时", GroupOrder = 10, Order = 10)]
    public string[] Protocols { get; set; } = [];

    [ConfigField("是否在终端输出普通运行日志；Dashboard 日志和本地保存单独工作。", Label = "输出日志", Default = "true", Group = "runtime",
        GroupLabel = "运行时", GroupIcon = "settings", GroupDescription = "运行时行为与日志设置。", GroupOrder = 10, Order = 20)]
    public bool EnableLog { get; set; } = true;

    [ConfigField("在消息日志中显示群 ID 和用户 ID；修改后即时生效。", Label = "显示群与用户 ID", Default = "false", Group = "runtime",
        GroupLabel = "运行时", GroupOrder = 10, Order = 25)]
    public bool Showid { get; set; } = false;

    [ConfigField("保存系统、插件和适配器日志。", Label = "本地日志", Type = "section", Group = "logs", GroupLabel = "日志",
        GroupIcon = "folder", GroupDescription = "本地日志保存与自动清理。", GroupOrder = 15, Order = 30)]
    public LocalLogConfig Logs { get; set; } = new();

    [ConfigField("是否关闭交互式控制台输入；修改后重启生效。", Label = "禁用控制台输入", Default = "false", Group = "runtime", GroupLabel = "运行时",
        GroupOrder = 10, Order = 30)]
    public bool DisableConsoleInput { get; set; } = false;

    [ConfigField("访问 GitHub 资源时使用的代理前缀。", Label = "GitHub 代理", Default = "", Group = "updates", GroupLabel = "更新与主题",
        GroupIcon = "download", GroupDescription = "主程序更新来源和主题设置。", GroupOrder = 20, Order = 10)]
    public string? GithubProxy { get; set; }

    [ConfigField("宿主更新仓库，格式为 owner/repository。", Label = "宿主更新仓库", Default = "ShirokaProject/ShiroBot",
        Group = "updates", GroupLabel = "更新与主题", GroupOrder = 20, Order = 20)]
    public string HostUpdateRepository { get; set; } = "ShirokaProject/ShiroBot";

    /// <summary>Avalonia 宿主主题：Light / Dark / Auto。插件渲染未显式指定 Theme 时仍默认 Light。</summary>
    [ConfigField("Avalonia 宿主主题：Light、Dark 或 Auto（按时间切换，18:00–6:00 为深色）。", Label = "宿主主题", Default = "Auto",
        Options = ["Light", "Dark", "Auto"], Group = "updates", GroupLabel = "更新与主题", GroupOrder = 20, Order = 30)]
    public string AvaloniaTheme { get; set; } = "Auto";

    [ConfigField("所有者身份列表，格式 instanceId:userId；冒号用 %3A 转义。自动拥有管理员权限。", Label = "Owner 列表", Type = "users",
        Default = "[]", Group = "permissions", GroupLabel = "权限", GroupIcon = "shield",
        GroupDescription = "定义供插件权限检查使用的账号列表。", GroupOrder = 30, Order = 10)]
    public string[] OwnerList { get; set; } = [];

    [ConfigField("私聊推送重要信息给 Owner：自动更新结果、更新失败、需要重启或手动操作、新设备登录等；待确认的更新可直接回复消息确认或取消。关闭后下面各项都不推送。", Label = "推送 Owner 通知", Default = "true",
        Group = "notifications", GroupLabel = "通知", GroupIcon = "notifications",
        GroupDescription = "私聊推送给 Owner 的消息；Owner 需要在已启动的适配器实例上。", GroupOrder = 28, Order = 10)]
    public bool OwnerNotifications { get; set; } = true;

    [ConfigField("按类别选择推送给 Owner 的通知。", Label = "通知类别", Type = "section", Group = "notifications",
        GroupLabel = "通知", GroupOrder = 28, Order = 20)]
    public NotificationConfig Notifications { get; set; } = new();

    [ConfigField("管理员身份列表，格式 instanceId:userId；Owner 已自动拥有管理员权限。", Label = "Admin 列表", Type = "users", Default = "[]",
        Group = "permissions", GroupLabel = "权限", GroupOrder = 30, Order = 20)]
    public string[] AdminList { get; set; } = [];

    [ConfigField("每天定时更新插件、适配器和主程序。", Label = "自动更新", Type = "section", Group = "auto_update", GroupLabel = "自动更新",
        GroupIcon = "refresh", GroupDescription = "每天定时更新插件、适配器和主程序。", GroupOrder = 25, Order = 10)]
    public UpdateConfig Update { get; set; } = new();

    [ConfigField("宿主 Dashboard HTTP API 设置。", Label = "HTTP API", Type = "section", Group = "api", GroupLabel = "API",
        GroupIcon = "code", GroupDescription = "Dashboard 和外部工具访问主程序的 HTTP API。", GroupOrder = 40, Order = 10)]
    public ApiHostConfig Api { get; set; } = new();

    [ConfigField("插件群组范围、消息触发前缀和优先级设置。", Label = "插件路由", Type = "section", Group = "permissions", GroupLabel = "权限",
        GroupOrder = 30, Order = 30)]
    public PluginRouteConfig PluginRoutes { get; set; } = new()
    {
        Default = new PluginRouteRuleConfig
        {
            Mode = "blacklist",
            Groups = []
        }
    };
}

public sealed class LocalLogConfig
{
    [ConfigField("默认开启。写入运行目录的 logs 文件夹，Dashboard 历史按需从文件读取，不再保留内存历史副本。修改即时生效。", Label = "保存日志到本地", Default = "true",
        Order = 30)]
    public bool SaveToFile { get; set; } = true;

    [ConfigField("默认保留最近 3 个自然日的本地日志（含今天）；自动清理过期文件。关闭本地保存不会删除已有文件。", Label = "日志保留天数", Default = "3", Min = 1,
        Max = 3650, Order = 40)]
    public int RetentionDays { get; set; } = 3;

    public void Validate()
    {
        if (RetentionDays is < 1 or > 3650) throw new InvalidOperationException("日志保留天数必须是 1–3650 的整数。");
    }
}

/// <summary>The <c>[notifications]</c> table: which owner notifications are sent, under <see cref="CoreConfig.OwnerNotifications" />.</summary>
public sealed class NotificationConfig
{
    [ConfigField("发现主程序新版本、主程序自动更新的结果，以及更新后重启的情况。", Label = "主程序更新", Default = "true", Order = 10)]
    public bool HostUpdates { get; set; } = true;

    [ConfigField("发现插件新版本、插件自动更新的结果，以及需要重启才能完成的插件更新。", Label = "插件更新", Default = "true", Order = 20)]
    public bool PluginUpdates { get; set; } = true;

    [ConfigField("适配器自动更新的结果，以及需要重启才能完成的适配器更新。", Label = "适配器更新", Default = "true", Order = 30)]
    public bool AdapterUpdates { get; set; } = true;

    [ConfigField("从没登录过的设备（IP 与浏览器组合）用 API 密钥登录 Dashboard 或调用 API 时通知。", Label = "新设备登录", Default = "true", Order = 40)]
    public bool NewLogins { get; set; } = true;

    public bool SameAs(NotificationConfig other)
    {
        return HostUpdates == other.HostUpdates && PluginUpdates == other.PluginUpdates &&
               AdapterUpdates == other.AdapterUpdates && NewLogins == other.NewLogins;
    }
}

/// <summary>The <c>[update]</c> table: daily automatic updates.</summary>
public class UpdateConfig
{
    [ConfigField("每天在设定时间更新主程序；新版本先试运行，替换后自动重启。", Label = "自动更新主程序")]
    public bool Host { get; set; } = false;

    [ConfigField("每天在设定时间自动更新配置了 GitHub 仓库的已加载插件。", Label = "自动更新插件")]
    public bool Plugins { get; set; } = false;

    [ConfigField("不参与自动更新的插件 ID，例如自己修改过、想停留在当前版本的插件。", Label = "不自动更新的插件", Type = "array")]
    public string[] ExcludePlugins { get; set; } = [];

    [ConfigField("每天在设定时间从适配器市场更新已安装的适配器包。", Label = "自动更新适配器")]
    public bool Adapters { get; set; } = false;

    [ConfigField("不参与自动更新的适配器包 ID。", Label = "不自动更新的适配器", Type = "array")]
    public string[] ExcludeAdapters { get; set; } = [];

    [ConfigField("主版本号变化（如 1.x → 2.0）时不自动更新，只通知 Owner 手动更新；无法识别版本号时照常更新。", Label = "跳过大版本更新")]
    public bool SkipMajor { get; set; } = true;

    [ConfigField("自动更新的执行时间，格式 HH:mm，使用宿主所在系统的本地时区；到点后一小时内未运行的宿主当天跳过。", Label = "自动更新时间")]
    public string Time { get; set; } = AutoUpdateSchedule.DefaultTime;

    [ConfigField("自动更新时插件或适配器无法热替换（新版本已暂存，等待重启），或热替换后旧版本程序集未能释放时，自动重启宿主。", Label = "热更新失败时自动重启")]
    public bool RestartOnPending { get; set; } = true;

    /// <summary>Whether any automatic update is on.</summary>
    [TomlIgnore]
    [JsonIgnore]
    public bool Any => Plugins || Adapters || Host;

    public bool SameAs(UpdateConfig other)
    {
        return Plugins == other.Plugins && Adapters == other.Adapters && Host == other.Host &&
               SkipMajor == other.SkipMajor &&
               RestartOnPending == other.RestartOnPending &&
               string.Equals(Time, other.Time, StringComparison.Ordinal) &&
               ExcludePlugins.SequenceEqual(other.ExcludePlugins, StringComparer.Ordinal) &&
               ExcludeAdapters.SequenceEqual(other.ExcludeAdapters, StringComparer.Ordinal);
    }
}

public class ApiHostConfig
{
    public const string DefaultListenUrl = "http://127.0.0.1:7001";

    [ConfigField("启用 Dashboard 和外部工具访问主程序的 HTTP API。", Label = "启用 HTTP API")]
    public bool Enable { get; set; } = true;

    [ConfigField("启用宿主内嵌 Dashboard 页面。默认开启；修改后重启宿主生效。关闭后 HTTP API 和插件 Web 路由仍可使用。", Label = "内嵌 Dashboard")]
    public bool EnableDashboard { get; set; } = true;

    [ConfigField("API 服务监听的地址列表，格式 http(s)://主机:端口，例如 http://127.0.0.1:7001；0.0.0.0 允许局域网访问。修改后重启宿主生效。", Label = "监听地址", Type = "array")]
    public string[] ListenUrls { get; set; } = [DefaultListenUrl];

    [ConfigField("API 鉴权令牌，始终启用鉴权；留空时启动自动生成并保存。", Label = "API 密钥", Type = "password")]
    public string Token { get; set; } = string.Empty;

    [ConfigField("反向代理后的外部基础 URL 列表，例如 https://bot.example.com；插件生成链接使用第一个非空地址，空列表使用监听地址。", Label = "外部基础 URL", Type = "array")]
    public string[] PublicBaseUrl { get; set; } = [];

    [ConfigField("同一 IP 多次使用错误的 API 密钥后暂时拒绝它的所有 API 请求，防止暴力猜测密钥；没带密钥的请求不计入。修改即时生效。", Label = "错误密钥封禁", Default = "true")]
    public bool BanEnabled { get; set; } = true;

    [ConfigField("在统计时间内错误多少次后封禁。", Label = "封禁前允许错误次数", Default = "5", Min = 1, Max = 1000)]
    public int BanMaxFailures { get; set; } = 5;

    [ConfigField("统计错误次数的时间窗口（分钟）。", Label = "统计时间（分钟）", Default = "10", Min = 1, Max = 1440)]
    public int BanFindMinutes { get; set; } = 10;

    [ConfigField("封禁持续多久（分钟）。宿主重启后封禁解除；也可在控制台执行 api unban。", Label = "封禁时长（分钟）", Default = "30", Min = 1, Max = 525600)]
    public int BanMinutes { get; set; } = 30;

    [ConfigField("从不封禁的 IP 或网段（CIDR，例如 192.168.1.0/24）。默认包含本机，避免反向代理没传客户端地址时把所有人一起封掉。", Label = "不封禁的地址", Type = "array", Default = "[\"127.0.0.1\", \"::1\"]")]
    public string[] BanIgnore { get; set; } = ["127.0.0.1", "::1"];

    [ConfigField("可信的反向代理地址或网段。请求来自这些地址时，按 X-Forwarded-For 识别真实客户端 IP，用于封禁和登录记录；其他来源的 X-Forwarded-For 会被忽略。", Label = "可信反向代理", Type = "array", Default = "[\"127.0.0.1\", \"::1\"]")]
    public string[] TrustedProxies { get; set; } = ["127.0.0.1", "::1"];

    public string GetPrimaryBaseUrl()
    {
        return PublicBaseUrl.FirstOrDefault(url => !string.IsNullOrWhiteSpace(url))
               ?? ListenUrls.FirstOrDefault(url => !string.IsNullOrWhiteSpace(url)) ?? DefaultListenUrl;
    }

    /// <summary>Dashboard link that signs in with the API token; the Dashboard removes it from the address bar.</summary>
    public string GetDashboardLoginUrl()
    {
        return ToBrowsableUrl(GetPrimaryBaseUrl()).TrimEnd('/') + "/dashboard/" +
               (string.IsNullOrEmpty(Token) ? "" : "?token=" + Uri.EscapeDataString(Token));
    }

    // A wildcard listen address (0.0.0.0 in Docker) is not something a browser can open.
    private static string ToBrowsableUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Host is "0.0.0.0" or "[::]" or "::" or "+" or "*"
            ? new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.ToString()
            : url;
    }
}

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

public class ConfigManager(string? coreConfigPath = null)
{
    internal string CoreConfigPath { get; } = string.IsNullOrWhiteSpace(coreConfigPath)
        ? Path.Combine(HostPaths.Root, "config.toml")
        : Path.GetFullPath(coreConfigPath);

    private readonly TomlSerializerOptions _options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        IndentSize = 4,
        MaxDepth = 64,
        DefaultIgnoreCondition = TomlIgnoreCondition.WhenWritingNull
    };

    public async Task<CoreConfig> LoadCoreConfig()
    {
        try
        {
            if (!File.Exists(CoreConfigPath)) return await CreateDefaultConfig();
            var tomlString = await File.ReadAllTextAsync(CoreConfigPath);
            if (string.IsNullOrWhiteSpace(tomlString)) return await CreateDefaultConfig();
            var config = TomlSerializer.Deserialize<CoreConfig>(tomlString, _options);
            return config ?? await CreateDefaultConfig();
        }
        catch (Exception ex)
        {
            throw new Exception($"加载配置时出错:{ex.Message}");
        }

        //创建默认配置保存的方法
        async Task<CoreConfig> CreateDefaultConfig()
        {
            BotLog.Info("未找到配置文件，正在创建默认配置...");
            var defaultConfig = CreateConfigDefaults<CoreConfig>();
            var tomlString = SerializeToml(defaultConfig, _options);
            Directory.CreateDirectory(Path.GetDirectoryName(CoreConfigPath)!);
            await File.WriteAllTextAsync(CoreConfigPath, tomlString);
            return defaultConfig;
        }
    }

    public T? LoadPluginConfig<T>(string pluginDirectory) where T : class, new()
    {
        return LoadScopedConfig<T>(pluginDirectory, "插件目录");
    }

    public T? LoadAdapterConfig<T>(string adapterDirectory) where T : class, new()
    {
        return LoadScopedConfig<T>(adapterDirectory, "适配器目录");
    }

    public T? LoadConfig<T>(string configPath, string scopeName) where T : class, new()
    {
        try
        {
            var normalizedConfigPath = Path.GetFullPath(configPath);
            var directory = Path.GetDirectoryName(normalizedConfigPath)
                            ?? throw new InvalidOperationException($"无法解析配置文件目录: {normalizedConfigPath}");

            Directory.CreateDirectory(directory);
            if (!File.Exists(normalizedConfigPath))
            {
                var newConfig = CreateConfigDefaults<T>();
                ConsoleOutput.Warning($"未找到{scopeName}配置文件 {normalizedConfigPath}，已生成默认配置，请前往配置。");
                SaveToml(normalizedConfigPath, newConfig, _options);
                return newConfig;
            }

            var toml = File.ReadAllText(normalizedConfigPath);
            var defaults = SerializeToml(CreateConfigDefaults<T>(), _options);
            var updatedToml = MergeToml(toml, defaults, false);
            if (updatedToml != toml)
            {
                File.WriteAllText(normalizedConfigPath, updatedToml);
                toml = updatedToml;
            }

            var config = TomlSerializer.Deserialize<T>(toml, _options);
            return config;
        }
        catch (Exception ex)
        {
            throw new Exception($"加载{scopeName}配置时出错: {configPath} - {ex.Message}", ex);
        }
    }

    public void SavePluginConfig<T>(string pluginDirectory, T config) where T : class
    {
        SaveScopedConfig(pluginDirectory, config);
    }

    public void SaveAdapterConfig<T>(string adapterDirectory, T config) where T : class
    {
        SaveScopedConfig(adapterDirectory, config);
    }

    public T? LoadScopedConfig<T>(string directory, string scopeName) where T : class, new()
    {
        return LoadConfig<T>(Path.Combine(directory, "config.toml"), scopeName);
    }

    private static bool IsTomlHeader(string trimmed)
    {
        if (!trimmed.StartsWith('[') || !trimmed.EndsWith(']')) return false;

        if (trimmed.StartsWith("[[") && trimmed.EndsWith("]]")) return trimmed[2..^2].Trim().Length > 0;

        return trimmed[1..^1].Trim().Length > 0;
    }

    private static bool TryGetTomlKey(string line, out string key)
    {
        key = string.Empty;
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith('[')) return false;

        var equalsIndex = trimmed.IndexOf('=');
        if (equalsIndex <= 0) return false;

        key = trimmed[..equalsIndex].Trim();
        return !string.IsNullOrEmpty(key);
    }

    public void SaveScopedConfig<T>(string directory, T config) where T : class
    {
        SaveConfig(Path.Combine(directory, "config.toml"), config);
    }

    public void SaveConfig<T>(string configPath, T config) where T : class
    {
        SaveToml(configPath, config, _options);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Keep the existing instance service API compatible with compiled callers.")]
    public void SetConfigValue(string configPath, string keyPath, object? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);

        var normalizedConfigPath = Path.GetFullPath(configPath);
        Directory.CreateDirectory(Path.GetDirectoryName(normalizedConfigPath)!);

        var pathParts = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pathParts.Length == 0) throw new ArgumentException("配置键路径不能为空。", nameof(keyPath));

        var key = pathParts[^1];
        var sectionName = string.Join('.', pathParts[..^1]);
        var valueLiteral = FormatTomlValue(value);
        var patch = (sectionName.Length == 0 ? string.Empty : $"[{sectionName}]\n") + $"{key} = {valueLiteral}\n";
        var current = File.Exists(normalizedConfigPath) ? File.ReadAllText(normalizedConfigPath) : string.Empty;
        var updated = MergeToml(current, patch, true);
        if (updated != current) File.WriteAllText(normalizedConfigPath, updated);
    }

    private static void SaveToml<T>(string configPath, T config, TomlSerializerOptions options) where T : class
    {
        var normalizedConfigPath = Path.GetFullPath(configPath);
        Directory.CreateDirectory(Path.GetDirectoryName(normalizedConfigPath)!);
        var tomlString = SerializeToml(config, options);
        if (!File.Exists(normalizedConfigPath) || new FileInfo(normalizedConfigPath).Length == 0)
        {
            File.WriteAllText(normalizedConfigPath, tomlString);
            return;
        }

        var original = File.ReadAllText(normalizedConfigPath);
        var updated = MergeToml(original, tomlString, true);
        if (updated != original) File.WriteAllText(normalizedConfigPath, updated);
    }

    private static string MergeToml(string current, string incoming, bool overwriteExisting)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            SyntaxParser.ParseStrict(incoming);
            return incoming;
        }

        var original = SyntaxParser.ParseStrict(current);
        var replacement = SyntaxParser.ParseStrict(incoming);
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var edits = new List<TomlEdit>();
        var matchedTables = new HashSet<TableSyntaxBase>();
        MergeSection(original.KeyValues, replacement.KeyValues, original.Tables.ChildrenCount > 0
                ? original.Tables.GetChild(0)!.Span.Offset
                : current.Length,
            true);

        foreach (var newTable in replacement.Tables)
        {
            var oldTable = original.Tables.FirstOrDefault(table =>
                !matchedTables.Contains(table) &&
                table.GetType() == newTable.GetType() &&
                string.Equals(table.Name!.ToString().Trim(), newTable.Name!.ToString().Trim(),
                    StringComparison.OrdinalIgnoreCase));

            if (oldTable is null)
            {
                var sectionText = newTable.ToString().TrimStart('\r', '\n');
                var separator = current.Length == 0 || current.EndsWith("\n\n", StringComparison.Ordinal)
                    ? string.Empty
                    : current.EndsWith('\n')
                        ? newline
                        : newline + newline;
                edits.Add(new TomlEdit(current.Length, 0, separator + ConvertNewlines(sectionText, newline),
                    edits.Count));
                continue;
            }

            matchedTables.Add(oldTable);
            var insertion = oldTable.Items.ChildrenCount > 0
                ? EndOfLine(oldTable.Items.GetChild(oldTable.Items.ChildrenCount - 1)!)
                : EndOfTableHeader(oldTable);
            MergeSection(oldTable.Items, newTable.Items, insertion, false);
        }

        if (edits.Count == 0) return current;

        // Apply source-span edits from the end, so earlier offsets remain valid.
        var updated = edits.OrderByDescending(edit => edit.Offset).ThenByDescending(edit => edit.Order)
            .Aggregate(current, (text, edit) => text.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text));

        SyntaxParser.ParseStrict(updated);
        return updated;

        void MergeSection(SyntaxList<KeyValueSyntax> oldItems, SyntaxList<KeyValueSyntax> newItems, int insertion,
            bool isRoot)
        {
            var additions = new StringBuilder();
            foreach (var newItem in newItems)
            {
                var key = newItem.Key!.ToString().Trim();
                if (isRoot && original.Tables.Any(table =>
                        string.Equals(table.Name!.ToString().Trim(), key, StringComparison.OrdinalIgnoreCase)))
                    // Empty collection defaults serialize as `providers = []`, but existing
                    // configs may represent the same property with [[providers]] tables.
                    // Keep the user's table representation and never emit both TOML forms.
                    continue;

                var oldItem = oldItems.FirstOrDefault(item =>
                    string.Equals(item.Key!.ToString().Trim(), key, StringComparison.OrdinalIgnoreCase));
                if (oldItem is null)
                {
                    additions.Append(ConvertNewlines(newItem.ToString(), newline));
                }
                else if (overwriteExisting)
                {
                    var oldValue = oldItem.Value!.Span;
                    var newValue = newItem.Value!.Span;
                    var literal = incoming.Substring(newValue.Offset, newValue.Length);
                    if (current.AsSpan(oldValue.Offset, oldValue.Length).SequenceEqual(literal)) continue;
                    edits.Add(new TomlEdit(oldValue.Offset, oldValue.Length, ConvertNewlines(literal, newline),
                        edits.Count));
                }
            }

            if (additions.Length <= 0) return;
            var prefix = insertion > 0 && current[insertion - 1] != '\n' ? newline : string.Empty;
            // Existing-section fields must precede any new tables appended at the same offset.
            edits.Add(new TomlEdit(insertion, 0, prefix + additions, -1));
        }

        int EndOfLine(KeyValueSyntax item)
        {
            return item.EndOfLineToken is { } eol
                ? eol.Span.Offset + eol.Span.Length
                : item.Span.Offset + item.Span.Length;
        }

        int EndOfTableHeader(TableSyntaxBase table)
        {
            return table.EndOfLineToken is { } eol
                ? eol.Span.Offset + eol.Span.Length
                : table.CloseBracket!.Span.Offset + table.CloseBracket.Span.Length;
        }
    }

    private static string ConvertNewlines(string text, string newline)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", newline, StringComparison.Ordinal);
    }

    private static string SerializeToml<T>(T config, TomlSerializerOptions options) where T : class
    {
        var toml = FormatToml(TomlSerializer.Serialize(config, options));
        var comments = typeof(T).GetProperties()
            .Select(property => new
            {
                Key = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name),
                Field = property.GetCustomAttributes(typeof(ConfigFieldAttribute), true)
                    .OfType<ConfigFieldAttribute>()
                    .FirstOrDefault()
            })
            .Where(item => item.Field is not null)
            .ToDictionary(
                item => item.Key,
                item => CreateConfigCommentLines(item.Field!),
                StringComparer.OrdinalIgnoreCase);

        if (comments.Count == 0) return toml;

        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var result = new List<string>(lines.Length + comments.Count * 2);
        var inTopLevel = true;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (IsTomlHeader(trimmed)) inTopLevel = false;

            if (inTopLevel && TryGetTomlKey(line, out var key) && comments.TryGetValue(key, out var commentLines))
                result.AddRange(commentLines);

            result.Add(line);
        }

        return string.Join(Environment.NewLine, result).TrimEnd() + Environment.NewLine;
    }

    private static T CreateConfigDefaults<T>() where T : class, new()
    {
        var config = new T();
        foreach (var property in typeof(T).GetProperties())
        {
            if (!property.CanWrite) continue;
            var field = property.GetCustomAttributes(typeof(ConfigFieldAttribute), true)
                .OfType<ConfigFieldAttribute>()
                .FirstOrDefault();
            if (field?.Default is not { } declaredDefault) continue;

            var targetType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value;
            if (targetType.IsInstanceOfType(declaredDefault)) value = declaredDefault;
            else if (targetType.IsEnum)
                value = declaredDefault is string enumName
                    ? Enum.Parse(targetType, enumName, true)
                    : Enum.ToObject(targetType, declaredDefault);
            else if (targetType.IsArray) value = ConvertArrayDefault(declaredDefault, targetType);
            else value = Convert.ChangeType(declaredDefault, targetType, CultureInfo.InvariantCulture);
            property.SetValue(config, value);
        }

        return config;
    }

    /// <summary>
    ///     数组默认值。枚举数组逐个转换，名称和数值都接受：组件自己定义的枚举交给 JsonSerializer 的话，
    ///     反射元数据缓存会拉住组件可回收的程序集，而且默认的 JSON 转换不认枚举名称。
    /// </summary>
    private static object? ConvertArrayDefault(object declaredDefault, Type arrayType)
    {
        var elementType = arrayType.GetElementType()!;
        var enumType = Nullable.GetUnderlyingType(elementType) ?? elementType;
        if (!enumType.IsEnum)
            return declaredDefault is string json
                ? JsonSerializer.Deserialize(json, arrayType)
                : JsonSerializer.Deserialize(JsonSerializer.Serialize(declaredDefault), arrayType);

        object?[] items = declaredDefault switch
        {
            string json =>
            [
                // Unaccepted JSON kinds are deliberately rejected by the default branch.
                // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault
                .. JsonSerializer.Deserialize<JsonElement[]>(json)!.Select(item => item.ValueKind switch
                {
                    JsonValueKind.String => (object?)item.GetString(),
                    JsonValueKind.Number => item.GetInt64(),
                    JsonValueKind.Null => null,
                    _ => throw new FormatException($"Enum array default must contain names or numbers: {json}")
                })
            ],
            Array array => [.. array.Cast<object?>()],
            _ => throw new FormatException($"Unsupported default for {arrayType.Name}: {declaredDefault}")
        };
        var result = Array.CreateInstance(elementType, items.Length);
        for (var i = 0; i < items.Length; i++)
            result.SetValue(items[i] switch
            {
                null => null,
                string name => Enum.Parse(enumType, name, true),
                var number => Enum.ToObject(enumType, Convert.ToInt64(number, CultureInfo.InvariantCulture))
            }, i);
        return result;
    }

    private static List<string> CreateConfigCommentLines(ConfigFieldAttribute field)
    {
        var comments = new List<string>();
        AddComment(field.Label);
        AddComment(field.Description);

        if (field.Options.Length > 0) AddComment("Options: " + string.Join(", ", field.Options));

        if (!double.IsNaN(field.Min) || !double.IsNaN(field.Max))
        {
            var min = double.IsNaN(field.Min) ? "-inf" : field.Min.ToString(CultureInfo.InvariantCulture);
            var max = double.IsNaN(field.Max) ? "+inf" : field.Max.ToString(CultureInfo.InvariantCulture);
            AddComment($"Range: {min}..{max}");
        }

        if (!string.IsNullOrWhiteSpace(field.Placeholder)) AddComment("Placeholder: " + field.Placeholder);

        return comments;

        void AddComment(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var normalized = line.Trim();
                if (normalized.Length == 0) continue;
                var comment = "# " + normalized;
                if (!comments.Contains(comment, StringComparer.Ordinal)) comments.Add(comment);
            }
        }
    }

    private static string FormatToml(string toml)
    {
        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var builder = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            var isTableHeader = trimmed.StartsWith('[') && trimmed.EndsWith(']');

            if (isTableHeader && builder.Length > 0)
            {
                var current = builder.ToString();
                if (!current.EndsWith("\n\n", StringComparison.Ordinal)) builder.AppendLine();
            }

            builder.AppendLine(line);
        }

        return builder.ToString();
    }

    /// <summary>
    ///     Replaces the whole value at <paramref name="keyPath" />, whatever TOML form it currently uses.
    ///     Lists and tables cannot be merged key by key: a list may be stored as <c>key = [...]</c> or as
    ///     <c>[[key]]</c> blocks, and a removed table key must disappear. All existing forms of the key,
    ///     including sub-tables, are removed first; a list of tables is then written as <c>[[key]]</c> blocks,
    ///     a table as a <c>[key]</c> block and anything else as <c>key = value</c>. Unrelated content and
    ///     comments are preserved.
    /// </summary>
    public void RemoveConfigValue(string configPath, string keyPath)
    {
        ReplaceConfigValue(configPath, keyPath, null, true);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822:Mark members as static",
        Justification = "Keep the existing instance service API compatible with compiled callers.")]
    public void ReplaceConfigValue(string configPath, string keyPath, object? value, bool remove = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPath);
        var normalizedConfigPath = Path.GetFullPath(configPath);
        Directory.CreateDirectory(Path.GetDirectoryName(normalizedConfigPath)!);

        var pathParts = keyPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (pathParts.Length == 0) throw new ArgumentException("配置键路径不能为空。", nameof(keyPath));
        var fullName = string.Join('.', pathParts);
        var parentName = string.Join('.', pathParts[..^1]);
        var leaf = pathParts[^1];

        var current = File.Exists(normalizedConfigPath) ? File.ReadAllText(normalizedConfigPath) : string.Empty;
        var newline = current.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var document = SyntaxParser.ParseStrict(current);
        var removals = new List<(int Start, int End)>();

        var parentItems = parentName.Length == 0
            ? document.KeyValues
            : document.Tables.OfType<TableSyntax>()
                .FirstOrDefault(table => SameTomlName(table.Name!.ToString(), parentName))?.Items;
        if (parentItems is not null)
            // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
            // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
            foreach (var item in parentItems)
            {
                if (!SameTomlName(item.Key!.ToString(), leaf)) continue;
                var end = item.EndOfLineToken is { } eol
                    ? eol.Span.Offset + eol.Span.Length
                    : item.Span.Offset + item.Span.Length;
                removals.Add((item.Span.Offset, end));
            }

        var tables = document.Tables.ToList();
        var tableRanges = new List<(int Start, int End)>();
        // Preserve the concrete enumerator and ordered parsing/early-exit behavior.
        // ReSharper disable once ForeachCanBeConvertedToQueryUsingAnotherGetEnumerator, ForeachCanBePartlyConvertedToQueryUsingAnotherGetEnumerator
        foreach (var table in tables)
        {
            var name = table.Name!.ToString().Trim();
            if (!SameTomlName(name, fullName) &&
                !name.StartsWith(fullName + ".", StringComparison.OrdinalIgnoreCase)) continue;
            // Stop at the table's last key: comments and blank lines after it introduce what follows.
            var end = table.Items.ChildrenCount > 0
                ? table.Items.GetChild(table.Items.ChildrenCount - 1) is { EndOfLineToken: { } eol }
                    ? eol.Span.Offset + eol.Span.Length
                    : table.Items.GetChild(table.Items.ChildrenCount - 1)!.Span.Offset +
                      table.Items.GetChild(table.Items.ChildrenCount - 1)!.Span.Length
                : table.EndOfLineToken is { } headerEol
                    ? headerEol.Span.Offset + headerEol.Span.Length
                    : table.CloseBracket!.Span.Offset + table.CloseBracket.Span.Length;
            tableRanges.Add((table.Span.Offset, end));
        }

        // Blank lines separating the removed tables from each other go with them, so rewriting a list
        // does not leave a growing gap behind.
        var firstRemovedTable = tableRanges.Count == 0 ? (int?)null : tableRanges.Min(range => range.Start);
        foreach (var (start, end) in tableRanges)
        {
            var extendedStart = start;
            if (start != firstRemovedTable)
            {
                var scan = start;
                while (scan > 0 && current[scan - 1] is ' ' or '\t' or '\r' or '\n') scan--;
                var lineEnd = current.IndexOf('\n', scan);
                if (lineEnd >= 0 && lineEnd < start) extendedStart = lineEnd + 1;
            }

            removals.Add((extendedStart, end));
        }

        var updated = current;
        foreach (var (start, end) in removals.OrderByDescending(range => range.Start))
            updated = updated.Remove(start, end - start);

        var block = value switch
        {
            IDictionary tableValue => $"[{fullName}]{newline}{FormatTomlTableBody(tableValue, newline, fullName)}",
            IList { Count: > 0 } list when list.Cast<object?>().All(item => item is IDictionary) =>
                string.Concat(list.Cast<IDictionary>().Select(element =>
                    $"[[{fullName}]]{newline}{FormatTomlTableBody(element, newline, fullName)}{newline}")),
            _ => null
        };

        if (remove)
        {
        }
        else if (block is null)
        {
            var patch = (parentName.Length == 0 ? string.Empty : $"[{parentName}]\n") +
                        $"{FormatTomlKey(leaf)} = {FormatTomlValue(value)}\n";
            updated = MergeToml(updated, patch, true);
        }
        else
        {
            // Blocks go where the old tables were, else at the end; a table must not precede root keys it could capture.
            var shift = removals.Where(range => firstRemovedTable is { } first && range.Start < first)
                .Sum(range => range.End - range.Start);
            var insertAt = firstRemovedTable is { } offset ? offset - shift : updated.Length;
            var beforeBlock = updated.AsSpan(0, insertAt);
            // Count complete line endings so CRLF's '\r' is not mistaken for a nonblank line.
            var prefix = insertAt == 0 || beforeBlock.EndsWith(newline + newline, StringComparison.Ordinal)
                ? string.Empty
                : beforeBlock.EndsWith(newline, StringComparison.Ordinal)
                    ? newline
                    : newline + newline;
            // Keep exactly one blank line after the block: reuse the one already there.
            var suffix = insertAt < updated.Length && updated[insertAt] is not ('\n' or '\r') ? newline : string.Empty;
            updated = updated.Insert(insertAt, prefix + block.TrimEnd('\r', '\n') + newline + suffix);
        }

        SyntaxParser.ParseStrict(updated);
        if (updated != current) File.WriteAllText(normalizedConfigPath, updated);
    }

    private static bool SameTomlName(string left, string right)
    {
        return string.Equals(
            string.Join('.', left.Split('.', StringSplitOptions.TrimEntries).Select(part => part.Trim('"'))),
            string.Join('.', right.Split('.', StringSplitOptions.TrimEntries).Select(part => part.Trim('"'))),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     Plain keys first, then nested tables as their own <c>[path.key]</c> sections and arrays of tables as
    ///     <c>[[path.key]]</c>, recursively, so nested config stays one key per line instead of a long inline table.
    /// </summary>
    private static string FormatTomlTableBody(IDictionary table, string newline, string path)
    {
        var body = new StringBuilder();
        var sections = new StringBuilder();
        foreach (var key in table.Keys.Cast<object>())
        {
            var name = FormatTomlKey(Convert.ToString(key, CultureInfo.InvariantCulture)!);
            var value = table[key];
            var child = $"{path}.{name}";
            switch (value)
            {
                case IDictionary nested:
                    sections.Append(newline).Append($"[{child}]{newline}")
                        .Append(FormatTomlTableBody(nested, newline, child));
                    break;
                case IList { Count: > 0 } list when list.Cast<object?>().All(item => item is IDictionary):
                    foreach (var element in list.Cast<IDictionary>())
                        sections.Append(newline).Append($"[[{child}]]{newline}")
                            .Append(FormatTomlTableBody(element, newline, child));
                    break;
                default:
                    body.Append($"{name} = {FormatTomlValue(value)}{newline}");
                    break;
            }
        }

        return body.Append(sections).ToString();
    }

    private static string FormatTomlKey(string key)
    {
        return key.Length > 0 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-')
            ? key
            : QuoteTomlString(key);
    }

    private static string FormatTomlValue(object? value)
    {
        return value switch
        {
            null => "\"\"",
            string text => QuoteTomlString(text),
            bool boolean => boolean ? "true" : "false",
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToString(value,
                CultureInfo.InvariantCulture)!,
            float or double or decimal => FormatTomlFloat(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            Enum enumValue => QuoteTomlString(enumValue.ToString()),
            TomlDateTime date => date.ToString(),
            IDictionary table => "{ " + string.Join(", ", table.Keys.Cast<object>().Select(key =>
                                     $"{FormatTomlKey(Convert.ToString(key, CultureInfo.InvariantCulture)!)} = {FormatTomlValue(table[key])}")) +
                                 " }",
            IEnumerable items and not string => FormatTomlArray(items),
            _ => QuoteTomlString(value.ToString() ?? string.Empty)
        };
    }

    // A whole number written as "1" would turn a float setting into an integer on the next load.
    private static string FormatTomlFloat(double value)
    {
        return double.IsNaN(value) ? "nan"
            : double.IsPositiveInfinity(value) ? "inf"
            : double.IsNegativeInfinity(value) ? "-inf"
            : value.ToString("R", CultureInfo.InvariantCulture) is var text &&
              text.IndexOfAny(['.', 'E', 'e']) < 0 ? text + ".0"
            : value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string FormatTomlArray(IEnumerable items)
    {
        var values = items.Cast<object?>().Select(FormatTomlValue);
        return "[" + string.Join(", ", values) + "]";
    }

    // TOML basic string: escape only quotes, backslashes and control characters. Non-ASCII text such as
    // Chinese names is written as-is (JSON serialization escaped it to \uXXXX).
    private static string QuoteTomlString(string value)
    {
        var builder = new StringBuilder(value.Length + 2).Append('"');
        foreach (var ch in value)
            switch (ch)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append(@"\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\t': builder.Append("\\t"); break;
                case '\n': builder.Append("\\n"); break;
                case '\f': builder.Append("\\f"); break;
                case '\r': builder.Append("\\r"); break;
                default:
                    if (char.IsControl(ch))
                        builder.Append("\\u").Append(((int)ch).ToString("X4", CultureInfo.InvariantCulture));
                    else builder.Append(ch);
                    break;
            }

        return builder.Append('"').ToString();
    }

    private sealed record TomlEdit(int Offset, int Length, string Text, int Order);
}