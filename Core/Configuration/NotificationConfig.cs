using ShiroBot.SDK.Config;

namespace ShiroBot.Configuration;

/// <summary>The <c>[notifications]</c> table: which owner notifications are sent, under <see cref="CoreConfig.OwnerNotifications" />.</summary>
public sealed class NotificationConfig
{
    [ConfigField("发现主程序新版本、主程序自动更新的结果，以及更新后重启的情况。", Label = "主程序更新", Default = "true", Order = 10)]
    public bool HostUpdates { get; set; } = true;

    [ConfigField("发现插件新版本、插件自动更新的结果，以及需要重启才能完成的插件更新。", Label = "插件更新", Default = "true", Order = 20)]
    public bool PluginUpdates { get; set; } = true;

    [ConfigField("适配器自动更新的结果，以及需要重启才能完成的适配器更新。", Label = "适配器更新", Default = "true", Order = 30)]
    public bool AdapterUpdates { get; set; } = true;

    [ConfigField("从没见过的浏览器 User-Agent 使用 API 密钥登录 Dashboard 或调用 API 时通知；IP 变化不会重复提醒。", Label = "新设备登录", Default = "true", Order = 40)]
    public bool NewLogins { get; set; } = true;

    public bool SameAs(NotificationConfig other)
    {
        return HostUpdates == other.HostUpdates && PluginUpdates == other.PluginUpdates &&
               AdapterUpdates == other.AdapterUpdates && NewLogins == other.NewLogins;
    }
}
