using System.Diagnostics;
using System.Text;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;
using ShiroBot.SDK.Plugin;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Commands;

internal sealed class PluginCommands(
    PluginManager pluginManager,
    HostEventDispatcher eventDispatcher,
    PluginRouteConfig routePolicy,
    HostRuntimeState runtimeState,
    CommandMarkets markets)
{
    private const string PluginUsage =
        "用法: plugin list | market | refresh | install <市场 ID> | load <插件> | unload <插件> | update [confirm|cancel <ID>] | actions | action <插件> <操作>";

    public async Task<string> HandleAsync(string[] input)
    {
        var arguments = input.Skip(2).ToArray();
        switch (input.Length > 1 ? input[1].ToLowerInvariant() : "list")
        {
            case "list":
                return BuildLoadedPluginsText(pluginManager.GetLoadedPluginSnapshot());
            case "market":
                return await markets.BuildPluginMarketTextAsync().ConfigureAwait(false);
            case "refresh":
                return $"插件市场已刷新，共 {(await markets.LoadPluginMarketAsync(true).ConfigureAwait(false)).Count} 个插件。";
            case "install":
                return arguments.Length == 0
                    ? "用法: plugin install <市场 ID>，可用 plugin market 查看"
                    : await InstallPluginFromMarketAsync(arguments[0]).ConfigureAwait(false);
            case "load":
                if (arguments.Length == 0) return "用法: plugin load <插件名|dll 路径>";
                await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, arguments[0])
                    .ConfigureAwait(false);
                return string.Empty; // the plugin manager reports the load itself
            case "unload":
                if (arguments.Length == 0) return "用法: plugin unload <插件>";
                await pluginManager.ScheduleUnloadPluginByName(eventDispatcher, arguments[0]).ConfigureAwait(false);
                return string.Empty;
            case "update":
                return await PendingUpdateCommand.HandleAsync(UpdateTarget.Plugin, arguments, CheckPluginUpdatesAsync)
                    .ConfigureAwait(false);
            case "actions":
                return await BuildPluginActionListAsync().ConfigureAwait(false);
            case "action":
                return await ExecutePluginActionAsync(arguments).ConfigureAwait(false);
            default:
                return PluginUsage;
        }
    }

    private async Task<string> InstallPluginFromMarketAsync(string id)
    {
        var entry = CommandMarkets.FindMarketEntry(await markets.LoadPluginMarketAsync().ConfigureAwait(false), id);
        if (entry is null) return $"插件市场中没有 {id}，可用 plugin market 查看。";
        if (MarketRelease.From(entry) is not { } release) return $"{id} 在插件市场中没有可下载的发布包。";

        CH.Info($"正在安装插件 {id} {release.Version}…");
        try
        {
            var result = await PluginUpdateService.InstallFromAssetAsync(pluginManager, eventDispatcher, routePolicy,
                release.AssetUrl, release.AssetName, release.Sha256, null, native: release.NativeAsset).ConfigureAwait(false);
            if (result.PendingRestart) runtimeState.RecommendRestart("plugin-update:" + id, result.Message);
            markets.RefreshInBackground();
            return result.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"插件 {id} 安装失败: {ex.Message}";
        }
    }

    private async Task<string> CheckPluginUpdatesAsync()
    {
        var plugins = pluginManager.GetLoadedPluginSnapshot()
            .Where(plugin => !string.IsNullOrWhiteSpace(plugin.GithubRepo))
            .ToList();

        if (plugins.Count == 0) return "当前没有配置 GithubRepo 的已加载插件。";

        var builder = new StringBuilder();
        foreach (var plugin in plugins)
            try
            {
                var (update, native) = await Updater.CheckPluginFilesAsync(plugin.GithubRepo!, plugin.Version);
                if (update is null)
                {
                    builder.AppendLine($"{plugin.Name}: 已是最新版本 ({plugin.Version})");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl) || string.IsNullOrWhiteSpace(update.AssetName))
                {
                    builder.AppendLine($"{plugin.Name}: 发现 {update.LatestVersion}，但 release 中没有 .zip 或 .dll 插件包。");
                    continue;
                }

                var request = new PluginUpdateRequest(
                    plugin.Name,
                    update.CurrentVersion,
                    update.LatestVersion,
                    update.ReleaseUrl,
                    update.ReleaseNotes,
                    update.AssetDownloadUrl,
                    plugin.AssemblyPath);
                var id = await Updater.RequestPluginFilesUpdateAsync(request, native);

                builder.AppendLine(
                    $"{plugin.Name}: {update.CurrentVersion} -> {update.LatestVersion} ({update.AssetName})，更新任务 {id}");
            }
            catch (Exception ex)
            {
                builder.AppendLine($"{plugin.Name}: 检查失败 - {ex.Message}");
            }

        return builder.ToString().TrimEnd();
    }

    private async Task<string> BuildPluginActionListAsync()
    {
        var actions = await PluginActions.ListAllAsync(pluginManager).ConfigureAwait(false);
        if (actions.Count == 0) return "当前没有插件注册操作。";

        var nameWidth = actions.Max(entry => $"plugin action {entry.PluginId} {entry.Action.Id}".Length) + 2;
        var text = new StringBuilder().AppendLine("插件操作").AppendLine(new string('-', 24));
        foreach (var group in actions.GroupBy(entry => entry.PluginId, StringComparer.OrdinalIgnoreCase))
        foreach (var (pluginId, action) in group)
            text.Append("  ")
                .Append($"plugin action {pluginId} {action.Id}".PadRight(nameWidth))
                .AppendLine(string.IsNullOrWhiteSpace(action.Description) ? action.Label : action.Description);

        return text.ToString().TrimEnd();
    }

    private async Task<string> ExecutePluginActionAsync(string[] arguments)
    {
        if (arguments.Length < 2) return "用法: plugin action <插件> <操作>，可用 plugin actions 查看列表";

        var pluginId = arguments[0];
        var actionId = arguments[1];
        var plugin = PluginActions.FindPlugin(pluginManager, pluginId);
        if (plugin is null) return $"未找到已加载插件: {pluginId}";

        var actions = await PluginActions.ListAsync(plugin).ConfigureAwait(false);
        if (actions is null) return $"插件 {pluginId} 正在卸载。";
        var descriptor =
            actions.FirstOrDefault(action => string.Equals(action.Id, actionId, StringComparison.OrdinalIgnoreCase));
        if (descriptor is null) return $"未找到插件操作: {actionId}";

        if (descriptor.RequiresConfirmation)
        {
            var prompt = string.IsNullOrWhiteSpace(descriptor.ConfirmationText)
                ? $"确认执行 {descriptor.Label}?"
                : descriptor.ConfirmationText;
            var answer = CH.ReadPrompt($"{prompt} [y/N] ").Trim();
            if (!string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)) return "已取消。";
        }

        var outcome = await PluginActions.ExecuteAsync(plugin, descriptor.Id).ConfigureAwait(false);
        if (outcome.Result is not { } result) return outcome.Message;

        var summary = result.Ok ? result.Message : $"操作失败: {result.Message}";
        if (string.IsNullOrWhiteSpace(result.Details)) return summary;
        // Details are meant to be read: they float above the prompt, headed like the Dashboard dialog.
        CH.Notice(result.Title ?? descriptor.Label, summary, result.Details, !result.Ok);
        return summary;
    }

    public IEnumerable<CH.ConsoleCommandOption> BuildCompletions()
    {
        yield return new CH.ConsoleCommandOption("plugin list", "显示已加载插件");
        yield return new CH.ConsoleCommandOption("plugin market", "浏览插件市场");
        yield return new CH.ConsoleCommandOption("plugin refresh", "重新拉取插件市场（跳过 24 小时缓存）");
        yield return new CH.ConsoleCommandOption("plugin install", "从插件市场安装: <ID>");
        yield return new CH.ConsoleCommandOption("plugin load", "热加载插件");
        yield return new CH.ConsoleCommandOption("plugin unload", "热卸载插件");
        yield return new CH.ConsoleCommandOption("plugin update", "检查插件更新");
        yield return new CH.ConsoleCommandOption("plugin actions", "显示插件注册的操作");
        yield return new CH.ConsoleCommandOption("plugin action", "执行插件操作: <插件> <操作>");

        foreach (var entry in markets.Plugins)
        {
            if (entry["id"]?.GetValue<string>() is not { } id || MarketRelease.From(entry) is null) continue;
            var installed = entry["installed"]?["version"]?.GetValue<string>();
            var state = CommandMarkets.MarketState(entry, installed);
            if (installed is not null && !state.EndsWith("可更新", StringComparison.Ordinal)) continue;
            yield return new CH.ConsoleCommandOption($"plugin install {id}",
                $"{entry["name"]?.GetValue<string>() ?? id} · {state}");
        }

        var loaded = pluginManager.GetLoadedPluginSnapshot();
        var loadedNames = loaded.Select(plugin => plugin.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in loaded.OrderBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase))
            yield return new CH.ConsoleCommandOption($"plugin unload {plugin.Name}", $"热卸载 {plugin.DisplayName}");
        foreach (var candidate in pluginManager.GetLoadablePluginCandidates()
                     .OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
            if (!IsAlreadyLoadedCandidate(candidate, loadedNames))
                yield return new CH.ConsoleCommandOption($"plugin load {candidate}", $"热加载 {candidate}");

        foreach (var option in PendingUpdateCommand.BuildCompletions(UpdateTarget.Plugin, "plugin update")) yield return option;

        var actions = PluginActions.ListAllAsync(pluginManager).GetAwaiter().GetResult();
        var displayNames = loaded.ToDictionary(plugin => plugin.Name, plugin => plugin.DisplayName,
            StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in actions.GroupBy(entry => entry.PluginId, StringComparer.OrdinalIgnoreCase))
        {
            // The plugin step of "plugin action <plugin> <action>": its name and how many actions it has.
            var name = displayNames.TryGetValue(plugin.Key, out var displayName) &&
                       !string.Equals(displayName, plugin.Key, StringComparison.Ordinal)
                ? displayName + " · "
                : string.Empty;
            yield return new CH.ConsoleCommandOption($"plugin action {plugin.Key}", $"{name}{plugin.Count()} 个操作");
        }

        foreach (var (pluginId, action) in actions)
            yield return new CH.ConsoleCommandOption($"plugin action {pluginId} {action.Id}",
                string.IsNullOrWhiteSpace(action.Description) ? action.Label : action.Description);
    }

    private static bool IsAlreadyLoadedCandidate(string candidate, HashSet<string> loadedPluginNames)
    {
        if (loadedPluginNames.Contains(candidate)) return true;

        var withoutExtension = Path.GetFileNameWithoutExtension(candidate);
        if (!string.IsNullOrWhiteSpace(withoutExtension) && loadedPluginNames.Contains(withoutExtension)) return true;

        var directoryName = Path.GetDirectoryName(candidate.Replace('/', Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(directoryName))
        {
            return false;
        }

        {
            var lastDirectory = Path.GetFileName(directoryName);
            if (!string.IsNullOrWhiteSpace(lastDirectory) && loadedPluginNames.Contains(lastDirectory)) return true;
        }

        return false;
    }

    private static string BuildLoadedPluginsText(List<LoadedPluginHandle> plugins)
    {
        if (plugins.Count == 0) return "当前没有已加载插件。";

        var orderedPlugins = plugins
            .OrderBy(plugin => plugin.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var builder = new StringBuilder()
            .AppendLine("已加载插件")
            .AppendLine("名称 | 版本 | 程序集文件大小");
        long totalBytes = 0;

        foreach (var plugin in orderedPlugins)
        {
            var bytes = plugin.GetLoadedAssemblyFileBytes();
            totalBytes += bytes;
            builder.Append(plugin.Name)
                .Append(" | v")
                .Append(plugin.Version)
                .Append(" | ")
                .AppendLine(FormatBytes(bytes));
        }

        builder.Append("合计 | ")
            .Append(orderedPlugins.Count)
            .Append(" 个 | ")
            .AppendLine(FormatBytes(totalBytes));

        using var process = Process.GetCurrentProcess();
        builder.AppendLine()
            .Append("进程工作集（宿主 + 适配器 + 全部插件）: ")
            .Append(FormatBytes(process.WorkingSet64));

        return builder.ToString();
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = (double)bytes;
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{bytes} {units[unitIndex]}"
            : $"{value:0.##} {units[unitIndex]}";
    }
}
