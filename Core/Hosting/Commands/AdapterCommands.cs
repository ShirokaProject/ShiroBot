using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Plugin;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Commands;

internal sealed class AdapterCommands(
    AdapterManager adapterManager,
    AdapterPackageManager adapterPackages,
    ComponentReloadCoordinator reloadCoordinator,
    HostRuntimeState runtimeState,
    CommandMarkets markets)
{
    private const string AdapterUsage =
        "用法: adapter list | market | refresh | install <市场 ID> | create <包 ID> <实例 ID> | config|start|stop|reload|remove|actions <实例 ID> | action <实例 ID> <操作 ID>";

    private string BuildAdaptersText()
    {
        var instances = adapterPackages.ListInstances();
        return instances.Count == 0
            ? "当前没有已安装适配器实例。"
            : string.Join("\n", instances.Select(instance =>
                $"{instance.Id} | 包 {instance.PackageId} | {(adapterManager.LoadedIds.Contains(instance.Id, StringComparer.OrdinalIgnoreCase) ? "运行中" : "已停止")} | 配置 {instance.ConfigPath}"));
    }

    public async Task<string> HandleAsync(string[] input)
    {
        if (input.Length < 2 || string.Equals(input[1], "list", StringComparison.OrdinalIgnoreCase))
            return BuildAdaptersText();
        if (string.Equals(input[1], "market", StringComparison.OrdinalIgnoreCase))
            return await markets.BuildAdapterMarketTextAsync();
        if (string.Equals(input[1], "refresh", StringComparison.OrdinalIgnoreCase))
            return $"适配器市场已刷新，共 {(await markets.LoadAdapterMarketAsync(forceRefresh: true)).Count} 个适配器。";
        if (input.Length < 3) return AdapterUsage;
        if (string.Equals(input[1], "install", StringComparison.OrdinalIgnoreCase))
            return await InstallAdapterFromMarketAsync(input[2]);
        try
        {
            switch (input[1].ToLowerInvariant())
            {
                case "actions":
                    return string.Join(Environment.NewLine, (await adapterManager.GetActionsAsync(input[2]))
                        .Select(x => $"{x.Id}: {x.Label} - {x.Description}"));
                case "action":
                    if (input.Length < 4) return "用法: adapter action <实例 ID> <操作 ID>";
                    var actionResult = await adapterManager.ExecuteActionAsync(input[2], input[3]);
                    return actionResult.Message + (string.IsNullOrWhiteSpace(actionResult.Details) ? "" : Environment.NewLine + actionResult.Details);

                case "create":
                    if (input.Length < 4) return "用法: adapter create <包 ID> <实例 ID>";
                    var created = await reloadCoordinator.ExecuteAdapterMutationAsync(() =>
                        adapterManager.CreateInstanceAsync(adapterPackages, input[2], input[3], null));
                    return $"已创建停用实例 {created.Id}，请编辑 {created.ConfigPath}，然后 adapter start {created.Id}";
                case "config":
                    return adapterPackages.GetInstance(input[2])?.ConfigPath ?? $"未安装 Adapter 实例: {input[2]}";
                case "remove":
                    await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
                    {
                        await adapterManager.StopByIdAsync(input[2]);
                        adapterPackages.DeleteInstance(input[2]);
                        adapterManager.ForgetRemovedAdapter(input[2]);
                    });
                    return $"已删除 Adapter 实例: {input[2]}";
                case "start":
                    var package = adapterPackages.GetInstance(input[2]) ??
                                  throw new InvalidOperationException($"未安装 Adapter: {input[2]}");
                    if (!package.PackageEnabled)
                        throw new InvalidOperationException($"适配器包 {package.PackageId} 已关闭，请先打开适配器。");
                    await reloadCoordinator.ExecuteAdapterMutationAsync(() => adapterManager.LoadInstanceAsync(package));
                    adapterPackages.SetInstanceEnabled(package.Id, true);
                    return $"已启动 Adapter: {package.Id}";
                case "stop":
                    await reloadCoordinator.ExecuteAdapterMutationAsync(() => adapterManager.StopByIdAsync(input[2]));
                    adapterPackages.SetInstanceEnabled(input[2], false);
                    return $"已停止 Adapter: {input[2]}";
                case "reload":
                    await reloadCoordinator.ReloadAdapterByIdAsync(input[2]);
                    return $"已重载 Adapter: {input[2]}";
                default: return AdapterUsage;
            }
        }
        catch (Exception ex)
        {
            return "Adapter 操作失败: " + ex.Message;
        }
    }

    private async Task<string> InstallAdapterFromMarketAsync(string id)
    {
        var entry = CommandMarkets.FindMarketEntry(await markets.LoadAdapterMarketAsync().ConfigureAwait(false), id);
        if (entry is null) return $"适配器市场中没有 {id}，可用 adapter market 查看。";
        if (MarketRelease.From(entry) is not { } release) return $"{id} 在适配器市场中没有可下载的发布包。";

        CH.Info($"正在安装适配器 {id} {release.Version}…");
        try
        {
            var existed = adapterPackages.Get(id) is not null;
            var (probe, outcome) = await AdapterPackageInstaller.InstallFromAssetAsync(adapterPackages, adapterManager,
                reloadCoordinator, runtimeState,
                release.AssetUrl, release.AssetName, release.Sha256, null, true).ConfigureAwait(false);
            markets.RefreshInBackground();
            if (outcome.PendingRestart) return $"适配器 {probe.Id} 当前版本无法热替换，{probe.Version} 已暂存，将在重启宿主时替换。";
            if (outcome.Result!.StartError is { } startError)
                return $"适配器 {probe.Id} 已更新到 {probe.Version}，但启动失败: {startError}";
            return existed
                ? $"适配器 {probe.Id} 已更新到 {probe.Version}"
                : $"已安装适配器 {probe.Id} {probe.Version}，用 adapter create {probe.Id} <实例 ID> 创建实例。";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return $"适配器 {id} 安装失败: {ex.Message}";
        }
    }

    public IEnumerable<CH.ConsoleCommandOption> BuildCompletions()
    {
        yield return new CH.ConsoleCommandOption("adapter list", "列出适配器实例");
        yield return new CH.ConsoleCommandOption("adapter market", "浏览适配器市场");
        yield return new CH.ConsoleCommandOption("adapter refresh", "重新拉取适配器市场");
        yield return new CH.ConsoleCommandOption("adapter install", "从适配器市场安装: <ID>");
        yield return new CH.ConsoleCommandOption("adapter create", "创建实例: <包 ID> <新实例 ID>");
        yield return new CH.ConsoleCommandOption("adapter start", "启动已停止的实例");
        yield return new CH.ConsoleCommandOption("adapter stop", "停止运行中的实例");
        yield return new CH.ConsoleCommandOption("adapter reload", "重载运行中的实例");
        yield return new CH.ConsoleCommandOption("adapter config", "显示实例的配置文件路径");
        yield return new CH.ConsoleCommandOption("adapter remove", "删除实例及其配置");
        yield return new CH.ConsoleCommandOption("adapter actions", "显示实例注册的操作: <实例 ID>");
        yield return new CH.ConsoleCommandOption("adapter action", "执行适配器操作: <实例 ID> <操作 ID>");

        foreach (var entry in markets.Adapters)
        {
            if (entry["id"]?.GetValue<string>() is not { } id || MarketRelease.From(entry) is null) continue;
            var state = CommandMarkets.MarketState(entry, markets.InstalledAdapterVersion(id));
            if (markets.InstalledAdapterVersion(id) is not null && !state.EndsWith("可更新", StringComparison.Ordinal)) continue;
            yield return new CH.ConsoleCommandOption($"adapter install {id}",
                $"{entry["name"]?.GetValue<string>() ?? id} · {state}");
        }

        foreach (var package in adapterPackages.List())
            yield return new CH.ConsoleCommandOption($"adapter create {package.Id}",
                $"用适配器包 {package.Id} 创建实例，后接新实例 ID");
        var loaded = adapterManager.LoadedIds;
        foreach (var id in loaded.OrderBy(id => id, StringComparer.OrdinalIgnoreCase))
        {
            IReadOnlyList<PluginActionDescriptor> actions;
            try
            {
                actions = adapterManager.GetActionsAsync(id).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A stopped or failing provider must not break the console's completion menu.
                continue;
            }

            yield return new CH.ConsoleCommandOption($"adapter actions {id}", $"显示 {id} 注册的操作");
            if (actions.Count == 0) continue;
            yield return new CH.ConsoleCommandOption($"adapter action {id}", $"{actions.Count} 个操作");
            foreach (var action in actions)
                yield return new CH.ConsoleCommandOption($"adapter action {id} {action.Id}",
                    string.IsNullOrWhiteSpace(action.Description) ? action.Label : action.Description);
        }

        foreach (var instance in adapterPackages.ListInstances())
        {
            if (loaded.Contains(instance.Id, StringComparer.OrdinalIgnoreCase))
            {
                yield return new CH.ConsoleCommandOption($"adapter stop {instance.Id}", $"停止 {instance.Name}");
                yield return new CH.ConsoleCommandOption($"adapter reload {instance.Id}", $"重载 {instance.Name}");
            }
            else
            {
                yield return new CH.ConsoleCommandOption($"adapter start {instance.Id}", $"启动 {instance.Name}");
            }

            yield return new CH.ConsoleCommandOption($"adapter config {instance.Id}", $"显示 {instance.Name} 的配置文件路径");
            yield return new CH.ConsoleCommandOption($"adapter remove {instance.Id}", $"删除实例 {instance.Name} 及其配置");
        }
    }
}
