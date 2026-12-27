using System.Text.Json.Serialization;
using ShiroBot.SDK.Config;
using ShiroBot.Update;
using Tomlyn.Serialization;

namespace ShiroBot.Configuration;

/// <summary>The <c>[update]</c> table: scheduled updates and owner commands.</summary>
public class UpdateConfig
{
    [ConfigField("允许 Owner 在私聊中发送 #更新 更新主程序，或发送 #更新插件 更新插件和适配器。无需开启定时更新，沿用下方的排除、大版本和重启设置。",
        Label = "Owner 私聊更新指令", Default = "false")]
    public bool OwnerCommands { get; set; } = false;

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

    /// <summary>Whether any daily update is on. Owner commands never enable the schedule.</summary>
    [TomlIgnore]
    [JsonIgnore]
    public bool Any => Plugins || Adapters || Host;

    public bool SameAs(UpdateConfig other)
    {
        return OwnerCommands == other.OwnerCommands &&
               Plugins == other.Plugins && Adapters == other.Adapters && Host == other.Host &&
               SkipMajor == other.SkipMajor &&
               RestartOnPending == other.RestartOnPending &&
               string.Equals(Time, other.Time, StringComparison.Ordinal) &&
               ExcludePlugins.SequenceEqual(other.ExcludePlugins, StringComparer.Ordinal) &&
               ExcludeAdapters.SequenceEqual(other.ExcludeAdapters, StringComparer.Ordinal);
    }
}
