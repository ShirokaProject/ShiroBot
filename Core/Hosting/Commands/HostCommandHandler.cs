using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Http;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Plugin;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Commands;

internal static class HostCommandServices
{
    public static IServiceCollection AddHostCommands(this IServiceCollection services)
    {
        services.AddSingleton<CommandMarkets>();
        services.AddSingleton<PluginCommands>();
        services.AddSingleton<AdapterCommands>();
        services.AddSingleton<DataMigrationConsoleCommands>();
        services.AddSingleton<HostCommandHandler>();
        return services;
    }
}

internal sealed class HostCommandHandler(
    PluginCommands plugins,
    AdapterCommands adapters,
    DataMigrationConsoleCommands dataMigration,
    CommandMarkets markets,
    CoreConfig coreConfig,
    ConfigManager configManager,
    HostPowerControl powerControl,
    ApiAccessGuard? accessGuard = null)
{
    private static readonly IReadOnlyList<CH.ConsoleCommandOption> ConsoleCommands =
    [
        new("plugin", "插件: list|market|refresh|install|load|unload|update|actions|action"),
        new("adapter", "适配器: list|market|refresh|install|create|start|stop|reload|config|remove|actions|action"),
        new("export", "导出程序数据: [输出路径] [--no-config] [--no-adapters] [--no-plugins]"),
        new("import", "导入程序数据: <迁移包.zip> [--replace|--merge] [--preserve-api] [--no-restart] | status | cancel"),
        new("update", "检查或更新主程序"),
        new("restart", "重启程序"),
        new("api", "API 鉴权: token|bans|unban"),
        new("dashboard", "在浏览器中打开 Dashboard（自动登录）"),
        new("path", "打开当前程序目录"),
        new("log", "切换日志输出"),
        new("clear", "清除控制台"),
        new("exit", "退出程序"),
        new("quit", "退出程序")
    ];

    /// <summary>Commands that moved under plugin and adapter, with what to type now.</summary>
    private static readonly Dictionary<string, string> MovedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["plugins"] = "plugin list",
        ["load"] = "plugin load",
        ["unload"] = "plugin unload",
        ["actions"] = "plugin actions",
        ["action"] = "plugin action",
        ["adapters"] = "adapter list",
        ["help"] = "/（输入 / 列出全部命令）"
    };

    public Task StartAsync(Action onExit)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() =>
        {
            ready.TrySetResult();
            markets.RefreshInBackground();
            RunConsoleLoop(onExit);
        });
        return ready.Task;
    }

    private void RunConsoleLoop(Action onExit)
    {
        while (true)
        {
            var input = CH.ReadPrompt("> ", BuildCompletions);
            if (string.IsNullOrWhiteSpace(input)) continue;

            if (CH.IsEnabled ||
                input.StartsWith("log", StringComparison.CurrentCultureIgnoreCase))
            {
                var splitInput = input.Split(null as char[], StringSplitOptions.RemoveEmptyEntries);
                // One failing command (often a plugin's) must not end the loop: it runs in a fire-and-forget task,
                // so an escaped exception would silently stop the console from reading input.
                try
                {
                    switch (splitInput.FirstOrDefault()?.TrimStart('/').ToLowerInvariant())
                    {
                        case "exit":
                        case "quit":
                            onExit();
                            return;
                        case "plugin":
                            Print(plugins.HandleAsync(splitInput).GetAwaiter().GetResult());
                            break;
                        case "adapter":
                            Print(adapters.HandleAsync(splitInput).GetAwaiter().GetResult());
                            break;
                        case "export":
                        {
                            var tokens = DataMigrationCommand.SplitCommandLine(input);
                            Print(dataMigration.HandleExport(tokens[1..]).Message);
                            break;
                        }
                        case "import":
                        {
                            var tokens = DataMigrationCommand.SplitCommandLine(input);
                            var outcome = dataMigration.HandleImport(tokens[1..]);
                            Print(outcome.Message);
                            if (outcome.ExitConsoleLoop) return;
                            break;
                        }
                        case "restart":
                        {
                            var result = powerControl.Restart();
                            if (result.Ok)
                            {
                                CH.Info(result.Message);
                                return;
                            }

                            CH.Error(result.Message);
                            break;
                        }
                        case "api":
                            CH.WriteTerminalOnly("info", HandleApiCommand(splitInput));
                            break;
                        case "dashboard":
                            CH.WriteTerminalOnly("info", OpenDashboard());
                            break;
                        case "update":
                            Print(PendingUpdateCommand.HandleAsync(UpdateTarget.Host, [.. splitInput.Skip(1)], CheckHostUpdateAsync)
                                .GetAwaiter().GetResult());
                            break;
                        case "path":
                            var path = HostPaths.Root;
                            CH.Log("打开当前程序目录: " + path);
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = path,
                                UseShellExecute = true
                            });
                            break;
                        case "log":
                            CH.IsEnabled = !CH.IsEnabled;
                            CH.Log(CH.IsEnabled ? "已开启日志输出" : "已关闭日志输出");
                            break;
                        case "clear":
                            CH.Clear();
                            break;
                        case var moved when MovedCommands.TryGetValue(moved ?? "", out var replacement):
                            CH.Warning($"{moved} 已改为 {replacement}");
                            break;
                        default:
                            CH.Warning($"未知命令: {input}，输入 / 查看全部命令");
                            break;
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    CH.Error($"命令执行失败: {input} - {ex.Message}");
                }
            }
            else
            {
                CH.Warning("Log已被关闭，请输入 log 开启");
            }
        }
    }

    internal string HandleApiCommand(string[] splitInput)
    {
        if (splitInput.Length == 1) return BuildApiInfoText();

        if (string.Equals(splitInput[1], "bans", StringComparison.OrdinalIgnoreCase))
        {
            var bans = accessGuard?.GetBans() ?? [];
            return bans.Count == 0
                ? "当前没有被封禁的地址。"
                : string.Join(Environment.NewLine, bans.Select(ban =>
                    $"{ban.Address}  至 {ban.Until.ToLocalTime():yyyy-MM-dd HH:mm} 解除"));
        }

        if (string.Equals(splitInput[1], "unban", StringComparison.OrdinalIgnoreCase))
        {
            if (accessGuard is null) return "API 服务未启用，没有封禁记录。";
            System.Net.IPAddress? address = null;
            if (splitInput.Length >= 3 && !System.Net.IPAddress.TryParse(splitInput[2], out address))
                return "不是有效的 IP 地址: " + splitInput[2];
            return $"已解除 {accessGuard.Unban(address)} 个封禁。";
        }

        if (!string.Equals(splitInput[1], "token", StringComparison.OrdinalIgnoreCase))
            return "用法: api | api token [密钥] | api bans | api unban [IP]";

        coreConfig.Api.Token = splitInput.Length >= 3
            ? splitInput[2]
            : ApiHostConfig.GenerateToken();
        configManager.SaveConfig(configManager.CoreConfigPath, coreConfig);

        return "API 鉴权密钥已更新。" + Environment.NewLine + BuildApiInfoText();
    }

    private string BuildApiInfoText()
    {
        var baseUrl = coreConfig.Api.GetPrimaryBaseUrl();

        var text = new StringBuilder()
            .AppendLine("API 信息")
            .AppendLine(new string('-', 24))
            .AppendLine("启用: " + coreConfig.Api.Enable)
            .AppendLine("地址: " + baseUrl);
        if (coreConfig.Api.EnableDashboard)
            text.AppendLine("Dashboard（直接登录）: " + coreConfig.Api.GetDashboardLoginUrl());
        return text
            .AppendLine("鉴权: 始终开启")
            .AppendLine("密钥: " + coreConfig.Api.Token)
            .AppendLine("调用: Authorization: Bearer <key>")
            .ToString()
            .TrimEnd();
    }

    private static void Print(string text)
    {
        if (!string.IsNullOrEmpty(text)) CH.Info(text);
    }

    private async Task<string> CheckHostUpdateAsync()
    {
        if (string.IsNullOrWhiteSpace(coreConfig.HostUpdateRepository)) return "宿主没有配置 HostUpdateRepository。";

        var check = await HostSelfUpdater.CheckAsync(coreConfig.HostUpdateRepository).ConfigureAwait(false);
        if (!check.UpdateAvailable) return check.Reason ?? $"宿主: 已是最新版本 ({check.CurrentVersion})";
        if (!check.CanApply) return $"宿主: 发现 {check.LatestVersion}。{check.Reason}";
        var update = new GitHubReleaseUpdate(coreConfig.HostUpdateRepository, check.CurrentVersion,
            check.LatestVersion!,
            null, check.ReleaseUrl, check.ReleaseNotes, check.AssetDownloadUrl, check.AssetName);
        var id = await Updater.RequestHostUpdateAsync(update);
        return $"宿主: {check.CurrentVersion} -> {check.LatestVersion} ({check.AssetName})，更新任务 {id}";
    }

    /// <summary>Opens the Dashboard in the default browser, signed in by its token link.</summary>
    private string OpenDashboard()
    {
        if (!coreConfig.Api.Enable || !coreConfig.Api.EnableDashboard)
            return "Dashboard 未启用：在配置中开启 api.enable 与 api.enable_dashboard 后重启宿主。";

        var url = coreConfig.Api.GetDashboardLoginUrl();
        try
        {
            // The shell opens URLs with the default browser on Windows, macOS (open) and Linux (xdg-open).
            using var _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return "已在浏览器中打开 Dashboard。";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // No browser here (a server or container): the link still signs in from another machine's browser.
            return "无法打开浏览器，请手动访问（链接含 API 密钥，勿外传）:\n" + url;
        }
    }

    /// <summary>
    ///     Every command line with its arguments; the console offers them a word at a time. Sub-commands get their own
    ///     line so they are described, rather than shown only as a count of what follows.
    /// </summary>
    private IReadOnlyList<CH.ConsoleCommandOption> BuildCompletions()
    {
        var options = new List<CH.ConsoleCommandOption>(ConsoleCommands);
        options.AddRange(plugins.BuildCompletions());
        options.AddRange(adapters.BuildCompletions());
        options.AddRange(dataMigration.BuildCompletions());
        options.AddRange(PendingUpdateCommand.BuildCompletions(UpdateTarget.Host, "update"));
        options.Add(new CH.ConsoleCommandOption("api token", "生成新的 API 密钥"));
        return options;
    }
}
