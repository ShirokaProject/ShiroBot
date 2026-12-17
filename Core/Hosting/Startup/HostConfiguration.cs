using ShiroBot.Configuration;
using ShiroBot.Hosting.Logging;
using ShiroBot.SDK.Abstractions;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Startup;

/// <summary>The host directory stays independent of an explicitly selected TOML file.</summary>
internal sealed record HostConfiguration(string Root, ConfigManager Manager, CoreConfig Core)
{
    public string AdapterDirectory => Path.Combine(Root, "adapters");
    public string CacheDirectory => Path.Combine(Root, "cache");

    public static async Task<HostConfiguration?> LoadAsync(string root, string? configuredPath, HostLogHub logs)
    {
        var path = Path.Combine(root, "config.toml");
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            BotLog.Info("检测到命令行配置路径，使用指定的配置文件: " + configuredPath);
            if (!File.Exists(configuredPath))
            {
                BotLog.Error("指定的配置文件不存在: " + configuredPath);
                return null;
            }

            path = configuredPath;
        }
        else
        {
            BotLog.Info("加载核心配置文件: " + path);
        }

        var manager = new ConfigManager(path);
        var config = await manager.LoadCoreConfig().ConfigureAwait(false);
        config.Logs.Validate();
        logs.Configure(config.Logs, root);
        if (string.IsNullOrWhiteSpace(config.Api.Token))
        {
            config.Api.Token = ApiHostConfig.GenerateToken();
            manager.SaveConfig(manager.CoreConfigPath, config);
        }

        CH.IsEnabled = config.EnableLog;
        return new HostConfiguration(root, manager, config);
    }
}
