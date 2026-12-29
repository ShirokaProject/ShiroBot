using Avalonia;
using ShiroBot.Hosting;
using ShiroBot.Hosting.Commands;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Integrations.Avalonia;
using ShiroBot.SDK.Abstractions;
using ShiroBot.Update;

namespace ShiroBot;

public static class Program
{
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

        if (AdapterManagementCommand.TryRun(args)) return;
        if (DataMigrationCommand.TryRun(args)) return;

        await HostPowerControl.WaitForPredecessorAsync().ConfigureAwait(false);
        var options = HostOptions.Parse(args);
        var lifetime = new HostLifetime(options.Supervised);
        try
        {
            using var directoryLock = AcquireDirectoryLock();
            if (directoryLock is null) return;

            HostSelfUpdater.CleanupPrevious();
            using var logs = new HostLogHub();
            BotLog.SetDefault(new ConsoleLogger(logHub: logs));
            Terminal.ConsoleOutput.SetLogSink((level, message) => logs.Record("system", level, message));
            try
            {
                await using var host = new ShiroBotHost(lifetime, logs);
                using var signals = lifetime.ListenForShutdown();
                await host.RunAsync(options).ConfigureAwait(false);
            }
            finally
            {
                Terminal.ConsoleOutput.SetLogSink(null);
            }
        }
        catch (Exception ex)
        {
            Terminal.ConsoleOutput.Error("程序启动失败: " + ex.Message);
            Environment.ExitCode = 1;
        }
        finally
        {
            // Unix exec skips managed cleanup. Release the host, logs and directory lock first.
            lifetime.CompleteRestart();
        }
    }

    private static HostDirectoryLock? AcquireDirectoryLock()
    {
        try
        {
            var directoryLock = HostDirectoryLock.TryAcquire(HostPaths.Root);
            if (directoryLock is not null) return directoryLock;
            Console.Error.WriteLine($"此目录已有 ShiroBot 正在运行，不能重复启动: {HostPaths.Root}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("无法锁定宿主运行目录: " + error.Message);
        }

        Environment.ExitCode = 1;
        return null;
    }
}
