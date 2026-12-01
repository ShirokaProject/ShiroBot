using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using Avalonia;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Commands;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Http;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.Metadata;
using ShiroBot.Model.Discord;
using ShiroBot.Model.QQ;
using ShiroBot.Model.Telegram;
using ShiroBot.Packages;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using ShiroBot.SDK.Abstractions;
using ShiroBot.Update;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot;

public static class Program
{
    private static string BasePath => HostPaths.Root;

    /// <summary>
    ///     供 Avalonia 设计器（IDE 预览器）反射调用。预览器通过 <c>--method avalonia-remote</c>
    ///     加载本程序集并在入口类型上找此方法；它会自行替换 windowing platform，但要求 AppBuilder
    ///     自己声明渲染系统（这里固定 Skia，与运行时一致）。运行时本方法不参与 ShiroBot 的启动流程。
    /// </summary>
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<HeadlessHostApp>()
            .UseSkia()
            .UseHarfBuzz()
            .ConfigureFonts(SystemFontConfiguration.Apply);
    }

    public static async Task Main(string[] args)
    {
        // Lets the updater and the container entrypoint confirm this executable runs here before using it.
        if (args is [HostSelfUpdater.SelfCheckArgument])
        {
            Console.WriteLine(HostSelfUpdater.CurrentVersion);
            return;
        }

        if (await TryRunAdapterManagementCommandAsync(args).ConfigureAwait(false)) return;
        await HostPowerControl.WaitForPredecessorAsync().ConfigureAwait(false);
        HostDirectoryLock? acquiredLock;
        try
        {
            acquiredLock = HostDirectoryLock.TryAcquire(BasePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync("无法锁定宿主运行目录: " + error.Message);
            Environment.ExitCode = 1;
            return;
        }

        if (acquiredLock is null)
        {
            await Console.Error.WriteLineAsync($"此目录已有 ShiroBot 正在运行，不能重复启动: {BasePath}");
            Environment.ExitCode = 1;
            return;
        }

        var shutdownRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var powerControl = new HostPowerControl(() => shutdownRequested.TrySetResult());
        try
        {
            using var directoryLock = acquiredLock;
            HostSelfUpdater.CleanupPrevious();

            using var logHub = new HostLogHub();
            BotLog.SetDefault(new ConsoleLogger(logHub: logHub));
            await RunHostAsync(args, logHub, shutdownRequested, powerControl).ConfigureAwait(false);
        }
        finally
        {
            // Unix exec replaces the process without running managed cleanup. Dispose the log
            // hub and directory lock before starting the replacement, including on early returns.
            powerControl.CompleteRestart();
        }
    }

    private static async Task RunHostAsync(string[] args, HostLogHub logHub,
        TaskCompletionSource shutdownRequested, HostPowerControl powerControl)
    {
        var configOption = new Option<string?>("--config", "-c") { Description = "指定配置文件路径" };
        var adapterOption = new Option<string[]>("--adapter", "--adapter-path") { Description = "指定适配器 DLL 路径（可重复）" };
        var pluginOption = new Option<string?>("--plugin-dir") { Description = "指定插件文件夹路径（可以是相对路径或绝对路径）" };
        var noConsoleOption = new Option<bool>("--no-console") { Description = "禁用控制台交互输入" };

        var rootCommand = new RootCommand("ShiroBot 主程序")
            { adapterOption, pluginOption, configOption, noConsoleOption };
        var parserResult = rootCommand.Parse(args);

        CH.Info("ShiroBot 启动中...");
        CH.Info(BotMetadataProvider.StartupVersionText);
        RuntimeVersionBaseline.ReportIfOlder();

        var sharedAssemblies = new SharedAssemblyResolver();
        sharedAssemblies.Register(["ShiroBot.SDK"], AssemblyLoadContext.Default);
        var modelPackages = new ModelPackageRegistry(sharedAssemblies);
        PluginManager? pluginManager = null;
        CoreConfigWatcher? configWatcher = null;
        ServiceProvider? runtimeServices = null;
        IHostedService? hostHttpServer = null;
        TemporaryFileManager? temporaryFiles = null;
        AdapterManager? adapterManager = null;
        ComponentFileWatcher? componentWatcher = null;
        AutoUpdateScheduler? autoUpdates = null;
        var runtimeState = new HostRuntimeState(DateTimeOffset.UtcNow);
        PosixSignalRegistration? sigintRegistration = null;
        PosixSignalRegistration? sigtermRegistration = null;

        Updater.HostUpdateApplier = async (assetUrl, cancellationToken) =>
        {
            var result = await HostSelfUpdater.ApplyAsync(assetUrl, powerControl, cancellationToken)
                .ConfigureAwait(false);
            if (!result.Ok) throw new InvalidOperationException(result.Message);
        };

        ConsoleCancelEventHandler cancelKeyPressHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            shutdownRequested.TrySetResult();
        };
        Console.CancelKeyPress += cancelKeyPressHandler;

        if (!OperatingSystem.IsWindows())
        {
            sigintRegistration = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
            {
                context.Cancel = true;
                shutdownRequested.TrySetResult();
            });
            sigtermRegistration = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                shutdownRequested.TrySetResult();
            });
        }

        try
        {
            temporaryFiles = new TemporaryFileManager(Path.Combine(BasePath, "cache"));
            // ─── 核心配置 ───
            var coreConfigPath = Path.Combine(BasePath, "config.toml");
            var configuredCoreConfigPath = parserResult.GetValue(configOption);
            if (!string.IsNullOrWhiteSpace(configuredCoreConfigPath))
            {
                BotLog.Info("检测到命令行配置路径，使用指定的配置文件: " + configuredCoreConfigPath);
                if (!File.Exists(configuredCoreConfigPath))
                {
                    BotLog.Error("指定的配置文件不存在: " + configuredCoreConfigPath);
                    return;
                }

                coreConfigPath = configuredCoreConfigPath;
            }
            else
            {
                BotLog.Info("加载核心配置文件: " + coreConfigPath);
            }

            var coreConfigManager = new ConfigManager(coreConfigPath);
            var coreConfig = await coreConfigManager.LoadCoreConfig();
            coreConfig.Logs.Validate();
            logHub.Configure(coreConfig.Logs, BasePath);
            EnsureApiAuthKey(coreConfig, coreConfigManager, coreConfigPath);
            CH.IsEnabled = coreConfig.EnableLog;
            var groupRoutePolicy = coreConfig.PluginRoutes;

            // ─── 插件与平台 Model 目录 ───
            var pluginRootPath = Path.Combine(BasePath, "plugins");
            var commandPluginDirectory = parserResult.GetValue(pluginOption);
            if (!string.IsNullOrWhiteSpace(commandPluginDirectory))
            {
                BotLog.Info("检测到指定插件目录: " + commandPluginDirectory);
                if (!Directory.Exists(commandPluginDirectory))
                    BotLog.Info("指定插件目录不存在，回退到默认目录: " + pluginRootPath);
                else
                    pluginRootPath = commandPluginDirectory;
            }

            if (!Directory.Exists(pluginRootPath))
            {
                BotLog.Info("插件目录不存在，创建目录: " + pluginRootPath);
                Directory.CreateDirectory(pluginRootPath);
            }

            StartupTempCleanup.Run(BasePath, pluginRootPath);
            var shadowCleanup = DeferredShadowCleanup.RetryPending(pluginRootPath);
            if (shadowCleanup.Applied > 0) CH.Success($"已清理 {shadowCleanup.Applied} 个遗留插件影子目录。");
            if (shadowCleanup.Failed.Count > 0)
                runtimeState.RecommendRestart("shadow-cleanup", "旧插件文件仍有待清理项，建议检查占用后重启宿主。");
            foreach (var (path, error) in shadowCleanup.Failed)
                CH.Warning($"遗留插件影子目录清理失败，下次启动将重试: {path} - {error}");
            var deletedPlugins = StagedComponentUpdates.ApplyStagedDeletions(pluginRootPath);
            foreach (var id in deletedPlugins.Applied) CH.Success($"已删除待卸载插件: {id}");
            foreach (var (id, error) in deletedPlugins.Failed) CH.Warning($"删除插件 {id} 失败，下次启动将重试: {error}");

            // Updates that could not replace a running plugin are applied now, before anything is loaded.
            ReportStagedUpdates("插件", StagedComponentUpdates.ApplyStaged(pluginRootPath));

            // ─── 平台 Model 加载 ───
            modelPackages.RegisterBuiltIn(typeof(DiscordUser).Assembly);
            modelPackages.RegisterBuiltIn(typeof(QGroup).Assembly);
            modelPackages.RegisterBuiltIn(typeof(TelegramUser).Assembly);
            runtimeState.SetModelsCount(modelPackages.GetPackages().Count);

            // ─── 适配器目录与元数据（此处不启动适配器） ───
            var adapterRoot = Path.Combine(BasePath, "adapters");
            if (!Directory.Exists(adapterRoot))
            {
                BotLog.Info("适配器目录不存在，创建目录: " + adapterRoot);
                Directory.CreateDirectory(adapterRoot);
            }

            var adapterPackages = new AdapterPackageManager(adapterRoot, coreConfigPath);
            var deletedAdapters = adapterPackages.ApplyStagedDeletions();
            foreach (var id in deletedAdapters.Applied) CH.Success($"已删除待卸载适配器: {id}");
            foreach (var (id, error) in deletedAdapters.Failed) CH.Warning($"删除适配器 {id} 失败，下次启动将重试: {error}");
            ReportStagedUpdates("Adapter", adapterPackages.ApplyStagedUpdates());

            // Only now is the installed set final, and nothing has mapped a native library yet.
            var nativeCleanup = PluginRuntimeDependencyManager.CollectUnused([pluginRootPath, adapterRoot]);
            if (nativeCleanup.Removed > 0) CH.Success($"已清理 {nativeCleanup.Removed} 个不再使用的 native 依赖。");
            foreach (var (path, error) in nativeCleanup.Failed)
                CH.Warning($"native 依赖缓存清理失败，下次启动将重试: {path} - {error}");
            adapterPackages.InitializeInstances();
            var adapterPaths = ResolveAdapterPaths(coreConfig, parserResult.GetValue(adapterOption), adapterPackages);

            // ─── BotContext + 基础设施 ───
            var webPublicBaseUrl = coreConfig.Api.GetPrimaryBaseUrl();
            var webHostContext = new WebHostContext(webPublicBaseUrl, coreConfig.Api.Enable);
            var botContext = new BotContext(null, coreConfig.OwnerList, coreConfig.AdminList, webHostContext, logHub,
                temporaryFiles);
            botContext.AttachRuntimeState(runtimeState);
            var ownerNotifier = new OwnerNotifier(botContext, coreConfig);
            Updater.Initialize(ownerNotifier.NotifyAsync, coreConfig.GithubProxy);

            var hostEventDispatcher = new HostEventDispatcher(new Lock(), botContext.ReplySubscriptions, runtimeState,
                logHub,
                () => coreConfig.Showid, groupRoutePolicy);
            pluginManager = new PluginManager(botContext, sharedAssemblies, modelPackages, runtimeState, logHub);
            Updater.PluginUpdateApplier = async (request, cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(request.AssetDownloadUrl))
                    throw new InvalidOperationException("插件更新缺少下载地址。");
                var assetName = Path.GetFileName(new Uri(request.AssetDownloadUrl).LocalPath);
                var result = await PluginUpdateService.ApplyAsync(pluginManager, hostEventDispatcher, groupRoutePolicy,
                        request.PluginName, request.AssetDownloadUrl, assetName, request.LatestVersion,
                        cancellationToken)
                    .ConfigureAwait(false);
                BotLog.Info(result.Message);
            };

            // ─── Avalonia 渲染集成 ───
            try
            {
                var avaloniaRenderer = AvaloniaIntegration.PrepareRenderer(coreConfig.AvaloniaTheme);
                botContext.AttachRenderer(avaloniaRenderer);
                sharedAssemblies.Register(
                    ["Avalonia", "SkiaSharp", "HarfBuzzSharp", "MicroCom"],
                    AssemblyLoadContext.Default);
                CH.Success("Avalonia 渲染服务已启用。");
            }
            catch (Exception ex)
            {
                CH.Error("Avalonia 渲染服务启动失败: " + ex.Message);
            }

            // ─── 配置热重载 ───
            configWatcher = new CoreConfigWatcher(coreConfigPath, coreConfig, botContext, logHub, BasePath);

            // ─── 插件目录（宿主就绪后才加载） ───
            pluginManager.PluginRootPath = pluginRootPath;

            // ─── 适配器事件桥接 ───
            var adapterBridge = new AdapterEventBridge(hostEventDispatcher);
            adapterManager = new AdapterManager(
                adapterRoot,
                sharedAssemblies,
                modelPackages,
                botContext,
                adapterBridge,
                runtimeState,
                logHub);
            var reloadCoordinator = new ComponentReloadCoordinator(adapterManager);
            var services = new ServiceCollection();
            // Borrow process-owned instances; DI owns the HTTP service, route modules, command handler and update runner.
            // The existing TOML watcher updates this same instance. Options must not create a
            // second configuration snapshot or apply listener changes before the next restart.
            services.AddSingleton(Options.Create(coreConfig.Api));
            services.AddSingleton(coreConfigManager);
            services.AddSingleton(pluginManager);
            services.AddSingleton(hostEventDispatcher);
            services.AddSingleton(groupRoutePolicy);
            services.AddSingleton(webHostContext);
            services.AddSingleton(runtimeState);
            services.AddSingleton(logHub);
            services.AddSingleton(botContext);
            services.AddSingleton(modelPackages);
            services.AddSingleton(adapterManager);
            services.AddSingleton(reloadCoordinator);
            services.AddSingleton(adapterPackages);
            services.AddSingleton(powerControl);
            services.AddSingleton(coreConfig);
            services.AddSingleton<OwnerNotify>(ownerNotifier.NotifyAsync);
            // Wrong-key bans, the 登录 log and new-device notices for every /api/v1 request.
            services.AddSingleton(ownerNotifier);
            services.AddSingleton(new ApiAccessGuard(coreConfig.Api, logHub,
                Path.Combine(BasePath, "cache", "api-known-devices.json"),
                (text, token) => ownerNotifier.NotifyAsync(text, null, token, OwnerNotificationKind.NewLogin)));
            services.AddSingleton<IHostApiEndpoints, HostHttpServer.SecurityEndpoints>();
            services.AddSingleton(new SkippedMajorNotices(
                Path.Combine(BasePath, "cache", "auto-update-skipped-major.json")));
            services.AddSingleton(new HostUpdateResume(
                Path.Combine(BasePath, "cache", "auto-update-resume.json")));
            services.AddSingleton<AutoUpdateRunner>();
            services.AddSingleton<HostCommandHandler>();
            services.AddHostHttpServer();
            runtimeServices = services.BuildServiceProvider(new ServiceProviderOptions
                { ValidateScopes = true, ValidateOnBuild = true });
            hostHttpServer = runtimeServices.GetRequiredService<IHostedService>();
            await hostHttpServer.StartAsync(CancellationToken.None).ConfigureAwait(false);
            if (coreConfig.Api.Enable)
            {
                CH.Success("API 地址: " + webPublicBaseUrl);
                if (coreConfig.Api.EnableDashboard)
                    CH.Success("Dashboard 地址（点击直接登录）: " + coreConfig.Api.GetDashboardLoginUrl());
                CH.Warning("API 鉴权密钥: " + coreConfig.Api.Token);
            }

            if (shutdownRequested.Task.IsCompleted) return;
            CH.Info("宿主服务已就绪，开始逐个加载适配器...");
            await reloadCoordinator.ExecuteAdapterMutationAsync(async () =>
            {
                if (adapterPaths.Length > 0 || adapterPackages.ListInstances().Any(instance => instance.Active))
                {
                    var instances = adapterPackages.ListInstances().Where(instance => instance.Active).ToArray();
                    var installedPaths = adapterPackages.List().Select(package => package.AssemblyPath)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var path in adapterPaths.Where(path => !installedPaths.Contains(path)))
                    {
                        if (shutdownRequested.Task.IsCompleted) break;
                        await adapterManager.LoadAsync([path]).ConfigureAwait(false);
                    }
                    foreach (var instance in instances)
                    {
                        if (shutdownRequested.Task.IsCompleted) break;
                        try
                        {
                            await adapterManager.LoadInstanceAsync(instance).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            BotLog.Error($"Adapter 实例 {instance.Id} 加载失败: {ex.Message}");
                        }
                    }

                    CH.Success($"已加载 {adapterManager.LoadedIds.Count} 个 Adapter。 ");
                }
                else
                {
                    runtimeState.SetAdapter("none", "not_loaded");
                    runtimeState.RecordEvent("以无 adapter 模式启动");
                }
            }).ConfigureAwait(false);
            if (shutdownRequested.Task.IsCompleted) return;

            // Watchers and scheduled updates must not race the initial component load.
            componentWatcher = new ComponentFileWatcher(adapterPaths, reloadCoordinator);
            pluginManager.EnableFileHotReload(hostEventDispatcher, groupRoutePolicy);
            var autoUpdateRunner = runtimeServices.GetRequiredService<AutoUpdateRunner>();
            autoUpdates = new AutoUpdateScheduler(coreConfig, autoUpdateRunner.RunAsync,
                Path.Combine(BasePath, "cache", "auto-update-last-run"));
            if (coreConfig.Update.Any)
                CH.Info($"已开启自动更新，每天 {coreConfig.Update.Time} 检查更新。");
            // A host update restarted into this process: report it and finish the run once plugins are loaded.
            _ = autoUpdates.RunNowAsync(autoUpdateRunner.ResumeAsync);

            // ─── 控制台交互 ───
            var configuredConsoleOption = parserResult.GetValue(noConsoleOption);
            var hasConsole = Environment.UserInteractive && !Console.IsInputRedirected && !Console.IsOutputRedirected;
            var enableConsoleInput = hasConsole && !configuredConsoleOption && !coreConfig.DisableConsoleInput;

            if (enableConsoleInput)
            {
                var commandHandler = runtimeServices.GetRequiredService<HostCommandHandler>();
                var exitRequested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var consoleReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = Task.Run(() => commandHandler.RunConsoleLoop(exitRequested, consoleReady));
                await consoleReady.Task;

                CH.Info("控制台已就绪，开始在后台加载插件...");
                _ = pluginManager.ScheduleInitialPluginLoad(
                    [.. PluginManager.EnumeratePluginEntryAssemblies(pluginRootPath)],
                    hostEventDispatcher,
                    groupRoutePolicy);

                var completedTask = await Task.WhenAny(exitRequested.Task, shutdownRequested.Task);
                if (completedTask == shutdownRequested.Task) CH.Info("收到进程停止信号，正在安全退出...");
                return;
            }

            var reasons = new List<string>();
            if (!hasConsole) reasons.Add("检测到非交互终端");
            if (configuredConsoleOption) reasons.Add("命令行参数 --no-console 已启用");
            if (coreConfig.DisableConsoleInput) reasons.Add("配置项 disable_console_input = true");
            CH.Info($"已禁用控制台命令输入: {string.Join("，", reasons)}");

            CH.Info("开始在后台加载插件...");
            _ = pluginManager.ScheduleInitialPluginLoad(
                [.. PluginManager.EnumeratePluginEntryAssemblies(pluginRootPath)],
                hostEventDispatcher,
                groupRoutePolicy);

            await shutdownRequested.Task;
            CH.Info("收到进程停止信号，正在安全退出...");
        }
        catch (Exception ex)
        {
            CH.Error("程序启动失败: " + ex.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            Console.CancelKeyPress -= cancelKeyPressHandler;
            sigintRegistration?.Dispose();
            sigtermRegistration?.Dispose();

            autoUpdates?.Dispose();
            pluginManager?.BeginShutdown();
            componentWatcher?.Dispose();
            configWatcher?.Dispose();

            if (hostHttpServer is not null)
                try
                {
                    await hostHttpServer.StopAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CH.Warning("停止宿主 API 服务时出现异常: " + ex.Message);
                }

            if (runtimeServices is not null)
                try
                {
                    await runtimeServices.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CH.Warning("释放宿主服务时出现异常: " + ex.Message);
                }

            if (adapterManager is not null)
                try
                {
                    await adapterManager.StopForShutdownAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    CH.Warning("停止适配器时出现异常: " + ex.Message);
                }

            try
            {
                AvaloniaIntegration.Shutdown();
            }
            catch (Exception ex)
            {
                CH.Warning("关停 Avalonia 渲染服务时出现异常: " + ex.Message);
            }

            // Hot unload performs plugin cleanup and collectible ALC checks. Process teardown
            // releases the remaining plugin and adapter contexts directly.
            temporaryFiles?.Dispose();
            if (powerControl.ExitCode != 0) Environment.ExitCode = powerControl.ExitCode;
        }
    }

    private static void ReportStagedUpdates(
        string kind,
        (IReadOnlyList<string> Applied, IReadOnlyList<(string Id, string Error)> Failed) result)
    {
        foreach (var id in result.Applied) CH.Success($"已应用暂存的{kind}更新: {id}");
        foreach (var (id, error) in result.Failed) CH.Error($"应用暂存的{kind}更新失败，将在下次启动时重试: {id} - {error}");
    }

    private static void EnsureApiAuthKey(CoreConfig coreConfig, ConfigManager manager, string configPath)
    {
        if (!string.IsNullOrWhiteSpace(coreConfig.Api.Token)) return;

        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        coreConfig.Api.Token = Convert.ToHexString(bytes).ToLowerInvariant();
        manager.SaveConfig(configPath, coreConfig);
    }

    private static string[] ResolveAdapterPaths(CoreConfig coreConfig, IReadOnlyList<string>? commandAdapterPaths,
        AdapterPackageManager packages)
    {
        if (commandAdapterPaths is { Count: > 0 })
        {
            var commandPaths = commandAdapterPaths.Where(File.Exists).Select(Path.GetFullPath).ToArray();
            foreach (var path in commandPaths) BotLog.Info("检测到命令行适配器路径: " + path);
            return commandPaths;
        }

        var configured = coreConfig.Protocols;
        var installed = packages.List();
        var paths = new List<string>();
        foreach (var value in configured.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            // Accept a DLL name or path, or an installed adapter's id or display name.
            var path = ResolveAdapterPath(value) ?? installed.FirstOrDefault(package =>
                string.Equals(package.Id, value.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(package.Name, value.Trim(), StringComparison.OrdinalIgnoreCase))?.AssemblyPath;
            // Files left behind by a deletion that could not finish yet are not an adapter to start.
            if (path is not null &&
                StagedComponentUpdates.IsPendingDeletion(Path.Combine(BasePath, "adapters"), path))
                continue;
            if (path is null)
            {
                // One stale entry must not keep the host (and its Dashboard) from starting.
                BotLog.Error($"未找到配置的 Adapter: {value}，已跳过。请检查核心配置中的 protocols。");
                continue;
            }

            paths.Add(path);
        }

        return
        [
            .. paths.Concat(packages.ListInstances().Where(instance => instance.Active)
                    .Select(instance => instance.AssemblyPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    private static string? ResolveAdapterPath(string configured)
    {
        if (File.Exists(configured)) return Path.GetFullPath(configured);
        var name = configured.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? configured[..^4]
            : configured;
        var root = Path.Combine(BasePath, "adapters");
        var flat = Path.Combine(root, name + ".dll");
        if (File.Exists(flat)) return flat;
        var folder = Path.Combine(root, name, name + ".dll");
        return File.Exists(folder) ? folder : null;
    }

    private static Task<bool> TryRunAdapterManagementCommandAsync(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "adapter", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(false);

        var adapterRoot = GetOptionValue(args, "--adapter-dir") is { Length: > 0 } configuredRoot
            ? Path.GetFullPath(configuredRoot)
            : Path.Combine(BasePath, "adapters");
        var packages = new AdapterPackageManager(adapterRoot, GetOptionValue(args, "--config"));
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "help";
        try
        {
            switch (action)
            {
                case "list":
                    var installed = packages.ListInstances();
                    foreach (var package in packages.List())
                        Console.WriteLine(
                            $"package={package.Id}\t{package.Version}\t{installed.Count(item => item.PackageId == package.Id)} instances");
                    if (installed.Count == 0)
                    {
                        Console.WriteLine("No adapter instances. Use adapter create <package-id> <unique-id>.");
                        break;
                    }

                    foreach (var adapter in installed)
                        Console.WriteLine(
                            $"{adapter.Id}\tpackage={adapter.PackageId}\t{(adapter.Enabled ? "enabled" : "disabled")}\t{adapter.ConfigPath}");
                    break;
                case "create":
                    var sourceId = GetCommandArgument(args, 2);
                    var instanceId = GetCommandArgument(args, 3);
                    var created = packages.CreateInstance(sourceId, instanceId, GetOptionValue(args, "--name"));
                    Console.WriteLine(
                        $"Created disabled instance {created.Id}; edit {created.ConfigPath}, then enable it.");
                    break;
                case "enable":
                case "disable":
                    var selectedId = GetCommandArgument(args, 2);
                    packages.SetInstanceEnabled(selectedId, action == "enable");
                    Console.WriteLine(
                        $"Instance {selectedId} {(action == "enable" ? "enabled" : "disabled")}; takes effect next start.");
                    break;
                case "config":
                    var selected = packages.GetInstance(GetCommandArgument(args, 2)) ??
                                   throw new InvalidOperationException("Adapter instance not found.");
                    Directory.CreateDirectory(Path.GetDirectoryName(selected.ConfigPath)!);
                    if (!File.Exists(selected.ConfigPath)) File.WriteAllText(selected.ConfigPath, "");
                    Console.WriteLine(selected.ConfigPath);
                    break;
                case "remove-package":
                    var removePackageId = GetCommandArgument(args, 2);
                    Console.WriteLine(packages.Uninstall(removePackageId)
                        ? $"Removed adapter package and all its instances: {removePackageId}."
                        : $"Adapter package {removePackageId} is uninstalled; files still in use are removed at the next start.");
                    break;
                case "verify":
                    var verifyPath = GetCommandArgument(args, 2);
                    var verifyRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "adapter_cli",
                        Guid.NewGuid().ToString("N"));
                    try
                    {
                        var probe = packages.Prepare(verifyPath, verifyRoot);
                        Console.WriteLine($"Valid adapter package: {probe.Id}");
                    }
                    finally
                    {
                        if (Directory.Exists(verifyRoot)) Directory.Delete(verifyRoot, true);
                    }

                    break;
                case "install":
                    var packagePath = GetCommandArgument(args, 2);
                    var workRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "adapter_cli",
                        Guid.NewGuid().ToString("N"));
                    try
                    {
                        var probe = packages.Prepare(packagePath, workRoot);
                        if (packages.Get(probe.Id) is not null &&
                            !args.Contains("--replace", StringComparer.OrdinalIgnoreCase))
                            throw new InvalidOperationException(
                                $"Adapter {probe.Id} is already installed. Pass --replace to replace it.");
                        var enabled = !args.Contains("--no-enable", StringComparer.OrdinalIgnoreCase);
                        var result = packages.Install(probe, enabled);
                        Console.WriteLine(
                            $"Installed package {result.Id} to {result.AssemblyPath}; create an instance with adapter create {result.Id} <unique-id>");
                    }
                    finally
                    {
                        if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
                    }

                    break;
                case "remove":
                case "uninstall":
                    var id = GetCommandArgument(args, 2);
                    packages.DeleteInstance(id);
                    Console.WriteLine($"Removed adapter instance {id}.");
                    break;
                default:
                    Console.WriteLine("Adapter management commands:");
                    Console.WriteLine("  ShiroBot adapter list [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter verify <dll|zip> [--adapter-dir <path>]");
                    Console.WriteLine(
                        "  ShiroBot adapter install <dll|zip> [--replace] [--no-enable] [--adapter-dir <path>]");
                    Console.WriteLine(
                        "  ShiroBot adapter create <package-id> <instance-id> [--name <name>] [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter config <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter enable|disable <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter remove <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter remove-package <package-id> [--adapter-dir <path>]");
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("Adapter command failed: " + ex.Message);
            Environment.ExitCode = 1;
        }

        return Task.FromResult(true);
    }

    private static string GetCommandArgument(string[] args, int index)
    {
        if (args.Length <= index || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new InvalidOperationException("Missing adapter command argument.");
        return args[index];
    }

    private static string? GetOptionValue(string[] args, string option)
    {
        for (var index = 0; index < args.Length - 1; index++)
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        return null;
    }
}