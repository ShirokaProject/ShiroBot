using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShiroBot.Configuration;

namespace ShiroBot.Hosting.Http;

internal interface IHostApiEndpoints
{
    void Map(RouteGroupBuilder api);
}

internal static class HostHttpServices
{
    public static IServiceCollection AddHostHttpServer(this IServiceCollection services)
    {
        services.AddSingleton<CoreConfigService>();
        services.AddSingleton<ComponentConfigService>();
        services.AddSingleton<PluginRouteService>();

        services.AddSingleton<IHostApiEndpoints, SecurityEndpoints>();
        services.AddSingleton<IHostApiEndpoints, SystemEndpoints>();
        services.AddSingleton<IHostApiEndpoints, DataMigrationEndpoints>();
        services.AddSingleton<IHostApiEndpoints, CoreConfigEndpoints>();
        services.AddSingleton<IHostApiEndpoints, ComponentConfigEndpoints>();
        services.AddSingleton<IHostApiEndpoints, PluginCatalogEndpoints>();
        services.AddSingleton<IHostApiEndpoints, PluginInstallEndpoints>();
        services.AddSingleton<IHostApiEndpoints, PluginManagementEndpoints>();
        services.AddSingleton<IHostApiEndpoints, PluginPageEndpoints>();
        services.AddSingleton<IHostApiEndpoints, ComponentActionEndpoints>();
        services.AddSingleton<IHostApiEndpoints, ComponentEndpoints>();
        services.AddSingleton<IHostApiEndpoints, AdapterInstallEndpoints>();
        services.AddSingleton<IHostApiEndpoints, DiagnosticsEndpoints>();
        services.AddSingleton<IHostedService, HostHttpServer>();
        return services;
    }
}
