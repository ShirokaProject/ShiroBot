using ShiroBot.SDK.Config;

namespace ShiroBot.Configuration;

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

    [ConfigField("是否在终端消息日志中显示群 ID 和用户 ID；Dashboard 日志始终记录 ID，可在运行日志页随时切换显示。修改后即时生效。", Label = "终端显示群与用户 ID", Default = "false", Group = "runtime",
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

    [ConfigField("设置 Owner 私聊更新指令和每日定时更新。", Label = "自动更新", Type = "section", Group = "auto_update", GroupLabel = "自动更新",
        GroupIcon = "refresh", GroupDescription = "设置 Owner 私聊更新指令和每日定时更新。", GroupOrder = 25, Order = 10)]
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
    [ConfigField("默认开启。当前运行写入 logs/latest.jsonl（退出或下次启动时归档为 yyyyMMdd-N.jsonl），登录审计独立写入 api-login-yyyyMMdd.jsonl。修改即时生效。", Label = "保存日志到本地", Default = "true",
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
