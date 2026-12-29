using System.CommandLine;

namespace ShiroBot.Hosting.Startup;

internal sealed record HostOptions(string? ConfigPath, string? PluginDirectory, string[] AdapterPaths, bool NoConsole, bool Supervised)
{
    public static HostOptions Parse(string[] args)
    {
        var configOption = new Option<string?>("--config", "-c") { Description = "指定配置文件路径" };
        var adapterOption = new Option<string[]>("--adapter", "--adapter-path") { Description = "指定适配器 DLL 路径（可重复）" };
        var pluginOption = new Option<string?>("--plugin-dir") { Description = "指定插件文件夹路径（可以是相对路径或绝对路径）" };
        var noConsoleOption = new Option<bool>("--no-console") { Description = "禁用控制台交互输入" };

        var supervisedOption = new Option<bool>("--supervised") { Description = "由外部管理器处理重启（退出码 75）" };
        var rootCommand = new RootCommand("ShiroBot 主程序")
            { adapterOption, pluginOption, configOption, noConsoleOption, supervisedOption };
        var result = rootCommand.Parse(args);

        return new HostOptions(result.GetValue(configOption), result.GetValue(pluginOption),
            result.GetValue(adapterOption) ?? [], result.GetValue(noConsoleOption), result.GetValue(supervisedOption));
    }
}
