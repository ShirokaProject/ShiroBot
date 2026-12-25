using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Hosting.Commands;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Events;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Http;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Packages;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using ShiroBot.Update;

namespace ShiroBot.Hosting;

internal static class HostServiceExtensions
{
    public static IServiceCollection AddShiroBot(this IServiceCollection services, HostConfiguration config,
        HostPowerControl power, HostLogHub logs, TemporaryFileManager temporaryFiles)
    {
        // The process owns these resources. In particular, adapters can use temporary files during shutdown.
        services.AddSingleton(logs);
        services.AddSingleton(temporaryFiles);
        services.AddSingleton(power);
        return services
            .AddHostCore(config)
            .AddHostPlugins()
            .AddHostAdapters(config)
            .AddHostSecurity(config)
            .AddHostHttpServer()
            .AddHostUpdates(config.CacheDirectory)
            .AddHostCommands();
    }

    private static IServiceCollection AddHostCore(this IServiceCollection services, HostConfiguration config)
    {
        var core = config.Core;
        services.AddSingleton(config);
        services.AddSingleton(config.Manager);
        services.AddSingleton(core);
        services.AddSingleton(core.PluginRoutes);
        // The TOML watcher mutates this instance. Listener changes still require a restart.
        services.AddSingleton(Options.Create(core.Api));
        services.AddSingleton(_ => new MessageActivityStore(Path.Combine(config.CacheDirectory, "overview-messages")));
        services.AddSingleton(provider =>
        {
            var runtimeState = new HostRuntimeState(DateTimeOffset.UtcNow);
            var (todayTotal, todayBuckets) = provider.GetRequiredService<MessageActivityStore>().GetTodayBucketsSnapshot();
            runtimeState.SeedMessageCounts(todayTotal, todayBuckets);
            return runtimeState;
        });
        services.AddSingleton<SharedAssemblyResolver>();
        services.AddSingleton<ModelPackageRegistry>();
        services.AddSingleton<ComponentStartup>();
        services.AddSingleton(_ => new WebHostContext(core.Api.GetPrimaryBaseUrl(), core.Api.Enable));
        services.AddSingleton(provider =>
        {
            var bot = new BotContext(null, core.OwnerList, core.AdminList,
                provider.GetRequiredService<WebHostContext>(), provider.GetRequiredService<HostLogHub>(),
                provider.GetRequiredService<TemporaryFileManager>());
            bot.AttachRuntimeState(provider.GetRequiredService<HostRuntimeState>());
            bot.AttachMessageActivity(provider.GetRequiredService<MessageActivityStore>());
            return bot;
        });
        services.AddSingleton(provider => new ContactDirectory(provider.GetRequiredService<BotContext>()));
        services.AddSingleton(provider => new HostEventDispatcher(new Lock(),
            provider.GetRequiredService<BotContext>().ReplySubscriptions,
            provider.GetRequiredService<HostRuntimeState>(), provider.GetRequiredService<HostLogHub>(),
            () => core.Showid, core.PluginRoutes, provider.GetRequiredService<MessageActivityStore>()));
        services.AddSingleton<OwnerNotifier>();
        services.AddSingleton<OwnerNotify>(provider => provider.GetRequiredService<OwnerNotifier>().NotifyAsync);
        return services;
    }

    private static IServiceCollection AddHostPlugins(this IServiceCollection services)
    {
        services.AddSingleton<PluginManager>();
        services.AddSingleton<PluginStartup>();
        return services;
    }

    private static IServiceCollection AddHostAdapters(this IServiceCollection services, HostConfiguration config)
    {
        services.AddSingleton(_ => new AdapterPackageManager(config.AdapterDirectory, config.Manager.CoreConfigPath));
        services.AddSingleton<AdapterEventBridge>();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<AdapterManager>(provider,
            config.AdapterDirectory));
        services.AddSingleton<ComponentReloadCoordinator>();
        services.AddSingleton<AdapterStartup>();
        return services;
    }

    private static IServiceCollection AddHostSecurity(this IServiceCollection services, HostConfiguration config)
    {
        services.AddSingleton(provider =>
        {
            var notifier = provider.GetRequiredService<OwnerNotifier>();
            return new ApiAccessGuard(config.Core.Api, provider.GetRequiredService<HostLogHub>(),
                Path.Combine(config.CacheDirectory, "api-known-devices.json"),
                (text, token) => notifier.NotifyAsync(text, null, token, OwnerNotificationKind.NewLogin));
        });
        return services;
    }
}
