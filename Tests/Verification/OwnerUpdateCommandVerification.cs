using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Configuration;
using ShiroBot.Hosting;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;
using ShiroBot.Update;

namespace ShiroBot.Verification;

internal static class OwnerUpdateCommandVerification
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("shirobot-owner-updates-").FullName;
        try
        {
            var manager = new ConfigManager(Path.Combine(root, "config.toml"));
            var config = new CoreConfig
            {
                OwnerList = ["main:owner", "main:second"], AdminList = ["main:admin"],
                OwnerNotifications = false, HostUpdateRepository = "",
                PluginRoutes = new PluginRouteConfig { MessagePrefix = "!" }
            };
            manager.SaveConfig(manager.CoreConfigPath, config);
            var settings = new HostConfiguration(root, manager, config);
            using var logs = new HostLogHub();
            using var files = new TemporaryFileManager(settings.CacheDirectory);
            await using var services = new ServiceCollection()
                .AddShiroBot(settings, new HostPowerControl(() => { }), logs, files).BuildServiceProvider();
            var bot = services.GetRequiredService<BotContext>();
            var adapter = new VerificationAdapter("qq");
            var other = new VerificationAdapter("qq");
            bot.RegisterAdapter(other, "other");
            bot.RegisterAdapter(adapter, "main");
            var messages = adapter.MessageService.Messages;
            var events = services.GetRequiredService<HostEventDispatcher>();
            events.MarkInitialPluginsReady();
            using var scheduler = services.GetRequiredService<HostUpdates>().StartScheduler();
            using var watcher = new CoreConfigWatcher(manager.CoreConfigPath, config, bot);
            var fields = CoreConfigService.GetSchema().Single(item => item.Key == "update").Fields!;
            if (config.Update.OwnerCommands || !fields.Any(field => field is { Key: "owner_commands", Type: "boolean" }))
                throw new Exception("The owner command switch must be visible and off by default.");
            await PublishAsync(Message("#更新"), false);
            await PublishAsync(Message("#更新插件"), false);
            await SetSwitchAsync(true);

            foreach (var text in new[] { "#更新", "#更新插件" })
            {
                var message = Message(text);
                await PublishAsync(message with { Channel = Channel.Group("group") }, false);
                await PublishAsync(message with { Sender = new User("admin") }, false);
                await PublishAsync(message with { Sender = new User("stranger") }, false);
                await PublishAsync(message with { InstanceId = "other" }, false);
                await PublishAsync(message with { InstanceId = null }, false);
                await PublishAsync(message with { Segments = [new QuoteSegment("q"), new TextSegment(text)] }, false);
                await PublishAsync(Message(text + " test"), false);
                await PublishAsync(Message("!" + text), false);
            }
            if (messages.Count != 0) throw new Exception("An ignored command sent a response.");

            // Hold a run open. Publishing must return without waiting, even on the adapter being updated.
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.MessageService.BeforeSend = () =>
                started.TrySetResult() ? release.Task : Task.CompletedTask;
            await PublishAsync(Message("  #更新  "), true);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await PublishAsync(Message("#更新插件"), true);
            release.SetResult();
            await WaitForIdleAsync(scheduler);
            if (messages.Count != 3 || !messages[0].Contains("正在进行") || !messages[1].Contains("检查主程序") ||
                !messages[2].Contains("未配置主程序更新仓库"))
                throw new Exception("Host-only update or contention response was incorrect: " + string.Join(", ", messages));

            await PublishAsync(Message("#更新插件"), true);
            await WaitForIdleAsync(scheduler);
            if (messages.Count != 5 || !messages[3].Contains("检查插件和适配器") || !messages[4].Contains("暂无可更新") ||
                adapter.MessageService.Sent.Any(sent => sent.Channel != Channel.Direct("owner")) ||
                other.MessageService.Messages.Count != 0 || File.Exists(Path.Combine(settings.CacheDirectory, "auto-update-last-run")))
                throw new Exception("Component command used the wrong scope, recipient or daily schedule.");

            await SetSwitchAsync(false);
            await PublishAsync(Message("#更新插件"), false);
            var resume = services.GetRequiredService<HostUpdateResume>();
            resume.AddStaged([new StagedComponentUpdate(StagedComponentUpdate.Adapter, "missing", "1", "2",
                new UserReference("main", "second"))]);
            resume.BeginHostUpdate("0.0.1", HostSelfUpdater.CurrentVersion, requestedBy: new UserReference("main", "owner"));
            await services.GetRequiredService<AutoUpdateRunner>().ResumeAsync(CancellationToken.None);
            if (messages.Count != 7 || !messages[5].Contains("missing") || adapter.MessageService.Sent[5].Channel.Id != "second" ||
                messages[6].Contains("missing") || !messages[6].Contains("更新成功") || adapter.MessageService.Sent[6].Channel.Id != "owner")
                throw new Exception("Restart reports were not scoped to the requesting owners.");
            Console.WriteLine("Owner update commands, permissions, hot switch, contention and restart replies passed.");

            async Task PublishAsync(MessageEvent message, bool handled)
            {
                await events.PublishAsync(message).WaitAsync(TimeSpan.FromSeconds(5));
                if (message.IsHandled() != handled) throw new Exception("Unexpected command routing: " + message);
            }

            async Task SetSwitchAsync(bool enabled)
            {
                var patch = JsonSerializer.SerializeToElement(new { update = new { owner_commands = enabled } });
                services.GetRequiredService<CoreConfigService>().ApplyPatch(patch, config.Api);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (config.Update.OwnerCommands != enabled) await Task.Delay(20, timeout.Token);
                if (config.Update.Any || (await manager.LoadCoreConfig()).Update.OwnerCommands != enabled)
                    throw new Exception("Owner commands must persist separately from scheduled updates.");
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    internal static MessageEvent Message(string text) => new()
    {
        Platform = "qq", InstanceId = "main", MessageId = Guid.NewGuid().ToString("N"),
        Channel = Channel.Direct("owner"), Sender = new User("owner"), Segments = [new TextSegment(text)]
    };

    internal static async Task WaitForIdleAsync(AutoUpdateScheduler scheduler)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (scheduler.IsRunning) await Task.Delay(10, timeout.Token);
    }
}
