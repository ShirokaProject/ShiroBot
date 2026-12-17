using System.Runtime.Loader;
using ShiroBot.Adapters;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Model.Discord;
using ShiroBot.Model.QQ;
using ShiroBot.Model.Telegram;
using ShiroBot.Packages;
using ShiroBot.Plugins.Loading;
using ShiroBot.SDK.Abstractions;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Startup;

/// <summary>Finalize the installed packages before anything loads their assemblies or native libraries.</summary>
internal sealed class ComponentStartup(
    HostConfiguration config,
    HostRuntimeState runtime,
    SharedAssemblyResolver shared,
    ModelPackageRegistry models,
    AdapterPackageManager packages)
{
    public (string PluginRoot, string[] AdapterPaths) Prepare(HostOptions options)
    {
        shared.Register(["ShiroBot.SDK"], AssemblyLoadContext.Default);
        var pluginRoot = ResolvePluginDirectory(options.PluginDirectory);
        PreparePlugins(pluginRoot);
        RegisterModels();
        PrepareAdapters();
        CleanNativeDependencies(pluginRoot);

        packages.InitializeInstances();
        var paths = AdapterPathResolver.Resolve(config.AdapterDirectory, config.Core, options.AdapterPaths, packages);
        return (pluginRoot, paths);
    }

    private string ResolvePluginDirectory(string? configured)
    {
        var root = Path.Combine(config.Root, "plugins");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            BotLog.Info("检测到指定插件目录: " + configured);
            if (Directory.Exists(configured)) return configured;
            BotLog.Info("指定插件目录不存在，回退到默认目录: " + root);
        }

        if (!Directory.Exists(root))
        {
            BotLog.Info("插件目录不存在，创建目录: " + root);
            Directory.CreateDirectory(root);
        }

        return root;
    }

    private void PreparePlugins(string root)
    {
        StartupTempCleanup.Run(config.Root, root);
        var cleanup = DeferredShadowCleanup.RetryPending(root);
        if (cleanup.Applied > 0) CH.Success($"已清理 {cleanup.Applied} 个遗留插件影子目录。");
        if (cleanup.Failed.Count > 0)
            runtime.RecommendRestart("shadow-cleanup", "旧插件文件仍有待清理项，建议检查占用后重启宿主。");
        foreach (var (path, error) in cleanup.Failed)
            CH.Warning($"遗留插件影子目录清理失败，下次启动将重试: {path} - {error}");

        var deleted = StagedComponentUpdates.ApplyStagedDeletions(root);
        foreach (var id in deleted.Applied) CH.Success($"已删除待卸载插件: {id}");
        foreach (var (id, error) in deleted.Failed) CH.Warning($"删除插件 {id} 失败，下次启动将重试: {error}");
        ReportStagedUpdates("插件", StagedComponentUpdates.ApplyStaged(root));
    }

    private void RegisterModels()
    {
        models.RegisterBuiltIn(typeof(DiscordUser).Assembly);
        models.RegisterBuiltIn(typeof(QGroup).Assembly);
        models.RegisterBuiltIn(typeof(TelegramUser).Assembly);
        runtime.SetModelsCount(models.GetPackages().Count);
    }

    private void PrepareAdapters()
    {
        if (!Directory.Exists(config.AdapterDirectory))
        {
            BotLog.Info("适配器目录不存在，创建目录: " + config.AdapterDirectory);
            Directory.CreateDirectory(config.AdapterDirectory);
        }

        var deleted = packages.ApplyStagedDeletions();
        foreach (var id in deleted.Applied) CH.Success($"已删除待卸载适配器: {id}");
        foreach (var (id, error) in deleted.Failed) CH.Warning($"删除适配器 {id} 失败，下次启动将重试: {error}");
        ReportStagedUpdates("Adapter", packages.ApplyStagedUpdates());
    }

    private void CleanNativeDependencies(string pluginRoot)
    {
        var cleanup = PluginRuntimeDependencyManager.CollectUnused([pluginRoot, config.AdapterDirectory]);
        if (cleanup.Removed > 0) CH.Success($"已清理 {cleanup.Removed} 个不再使用的 native 依赖。");
        foreach (var (path, error) in cleanup.Failed)
            CH.Warning($"native 依赖缓存清理失败，下次启动将重试: {path} - {error}");
    }

    private static void ReportStagedUpdates(string kind,
        (IReadOnlyList<string> Applied, IReadOnlyList<(string Id, string Error)> Failed) result)
    {
        foreach (var id in result.Applied) CH.Success($"已应用暂存的{kind}更新: {id}");
        foreach (var (id, error) in result.Failed) CH.Error($"应用暂存的{kind}更新失败，将在下次启动时重试: {id} - {error}");
    }
}
