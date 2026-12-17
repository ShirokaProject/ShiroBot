using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using ShiroBot.Adapters;
using ShiroBot.Configuration;
using ShiroBot.Hosting;
using ShiroBot.Hosting.Context;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Startup;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Plugins;

namespace ShiroBot.Verification;

internal static class HostHttpLifecycleVerification
{
    // An endpoint that throws must say why: an empty 500 leaves the dashboard with nothing to show.
    private static async Task AssertUnhandledErrorsAreReportedAsync(WebHostContext web, HttpClient client)
    {
        var url = web.MapGet("error-probe", "boom",
            _ => throw new InvalidOperationException("probe-failure-reason"));
        try
        {
            using var failed = await client.GetAsync(url);
            var body = await failed.Content.ReadAsStringAsync();
            if (failed.StatusCode != HttpStatusCode.InternalServerError ||
                failed.Content.Headers.ContentType?.MediaType != "application/json" ||
                !body.Contains("\"internal_error\"") || !body.Contains("probe-failure-reason"))
                throw new Exception($"Unhandled endpoint error was not reported: {(int)failed.StatusCode} {body}");

            // ReSharper disable once ShortLivedHttpClient
            using var anonymous = new HttpClient();
            using var hidden = await anonymous.GetAsync(url);
            var hiddenBody = await hidden.Content.ReadAsStringAsync();
            if (hidden.StatusCode != HttpStatusCode.InternalServerError ||
                !hiddenBody.Contains("\"internal_error\"") || hiddenBody.Contains("probe-failure-reason"))
                throw new Exception($"Unhandled endpoint error leaked to an anonymous caller: {hiddenBody}");
        }
        finally
        {
            web.UnregisterOwner("error-probe");
        }
    }

    private static async Task VerifyPluginConfigAsync(HttpClient client, string pluginRoot)
    {
        const string id = "SharedContractPluginProbe";
        const string url = "/api/v1/plugins/" + id + "/config";
        var directory = Directory.CreateDirectory(Path.Combine(pluginRoot, id)).FullName;
        File.Copy(typeof(SharedContractPluginProbe.SharedContractPluginProbe).Assembly.Location,
            Path.Combine(directory, id + ".dll"));
        var path = Path.Combine(directory, "config.toml");
        const string original = "port = 123 # keep this comment\n";
        await File.WriteAllTextAsync(path, original);
        var raw = await client.GetFromJsonAsync<JsonElement>(url + "/raw");

        using var rejected = await client.PatchAsJsonAsync(url, new
        {
            config = new { port = 456 }, routes = new { priority = "invalid" }
        });
        if (rejected.StatusCode != HttpStatusCode.BadRequest || await File.ReadAllTextAsync(path) != original)
            throw new Exception("Invalid route settings partially applied a component config patch.");

        using var accepted = await client.PatchAsJsonAsync(url, new
        {
            config = new { port = 456 }, routes = new { priority = 7 }
        });
        accepted.EnsureSuccessStatusCode();
        var result = await accepted.Content.ReadFromJsonAsync<JsonElement>();
        if (result.GetProperty("config_apply_status").GetString() != "pending_start" ||
            result.GetProperty("routes").GetProperty("priority").GetInt32() != 7 ||
            result.GetProperty("routes").GetProperty("declared_priority").GetInt32() != 5 ||
            result.GetProperty("config").GetProperty("port").GetInt32() != 456 ||
            await File.ReadAllTextAsync(path) != original.Replace("123", "456"))
            throw new Exception("An unloaded plugin lost its config, route priority or TOML comment.");

        using var stale = await client.PutAsJsonAsync(url + "/raw", new
        {
            content = original, revision = raw.GetProperty("revision").GetString()
        });
        if (stale.StatusCode != HttpStatusCode.Conflict || await File.ReadAllTextAsync(path) == original)
            throw new Exception("A stale raw editor overwrote a newer structured config patch.");
    }

    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "shiro-http-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)occupied.LocalEndpoint).Port}";
        var config = new CoreConfig
        {
            Api = new ApiHostConfig
                { Enable = false, EnableDashboard = false, ListenUrls = [origin], Token = "original" }
        };
        var path = Path.Combine(root, "config.toml");
        var manager = new ConfigManager(path);
        manager.SaveConfig(path, config);
        using var logs = new HostLogHub();
        var settings = new HostConfiguration(root, manager, config);
        using var files = new TemporaryFileManager(settings.CacheDirectory);
        var services = new ServiceCollection().AddShiroBot(settings, new HostPowerControl(() => { }), logs, files);
        // This fixture turns on HTTP after the disabled bind test and needs a working route registry.
        var web = new WebHostContext(origin, true);
        services.AddSingleton(web);
        PluginManager? plugins = null;
        AdapterManager? adapters = null;
        try
        {
            await using (var provider = services.BuildServiceProvider(new ServiceProviderOptions
                             { ValidateOnBuild = true, ValidateScopes = true }))
            {
                plugins = provider.GetRequiredService<PluginManager>();
                plugins.PluginRootPath = Path.Combine(root, "plugins");
                adapters = provider.GetRequiredService<AdapterManager>();
                var bot = provider.GetRequiredService<BotContext>();
                if (!ReferenceEquals(provider.GetRequiredService<IOptions<ApiHostConfig>>().Value, config.Api) ||
                    !ReferenceEquals(bot.TemporaryFiles, files) || !ReferenceEquals(bot.WebHost, web))
                    throw new Exception("HTTP host did not use the live process configuration and services.");

                var server = provider.GetRequiredService<IHostedService>();
                try
                {
                    // Disabled API must not bind, even when its configured port is already occupied.
                    await server.StartAsync(CancellationToken.None);
                    await server.StopAsync(CancellationToken.None);
                    config.Api.Enable = true;
                    var bindFailed = false;
                    try
                    {
                        await server.StartAsync(CancellationToken.None);
                    }
                    catch (IOException)
                    {
                        bindFailed = true;
                    }

                    if (!bindFailed) throw new Exception("Occupied listener did not fail.");
                    occupied.Stop();
                    using (var canceled = new CancellationTokenSource())
                    {
                        await canceled.CancelAsync();
                        try
                        {
                            await server.StartAsync(canceled.Token);
                            throw new Exception("Canceled startup unexpectedly succeeded.");
                        }
                        catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
                    }
                    // A failed start must release the nested host and allow a clean retry.
                    await server.StartAsync(CancellationToken.None);
                    await server.StartAsync(CancellationToken.None);
                    // The isolated HTTP fixture owns this client for the complete listener lifetime.
                    // ReSharper disable once UseObjectOrCollectionInitializer, ShortLivedHttpClient
                    using var client = new HttpClient();
                    client.BaseAddress = new Uri(origin);
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "original");
                    using var authenticated = await client.GetAsync("/api/v1/auth");
                    authenticated.EnsureSuccessStatusCode();
                    await AssertUnhandledErrorsAreReportedAsync(web, client);
                    await VerifyPluginConfigAsync(client, plugins.PluginRootPath);
                    using (new CoreConfigWatcher(path, config, bot))
                    {
                        var updated = await manager.LoadCoreConfig();
                        updated.Api.Token = "rotated";
                        // Listener settings are saved/live-visible but still take effect only on restart.
                        updated.Api.Enable = false;
                        updated.Api.ListenUrls = ["http://127.0.0.1:0"];
                        manager.SaveConfig(path, updated);
                        var deadline = DateTime.UtcNow.AddSeconds(10);
                        while (config.Api.Token != "rotated" && DateTime.UtcNow < deadline) await Task.Delay(50);
                        if (config.Api.Token != "rotated")
                            throw new Exception("TOML watcher did not update live Options.");
                        using var rejected = await client.GetAsync("/api/v1/auth");
                        if (rejected.StatusCode != HttpStatusCode.Unauthorized)
                            throw new Exception("Old token remained valid.");
                        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "rotated");
                        using var accepted = await client.GetAsync("/api/v1/auth");
                        accepted.EnsureSuccessStatusCode();
                    }

                    // HTTP service shutdown must leave shared process services usable.
                    await server.StopAsync(CancellationToken.None);
                    await server.StopAsync(CancellationToken.None);
                }
                finally
                {
                    await server.StopAsync(CancellationToken.None);
                }
            }

            logs.Record("ownership-probe", "info", "still-owned-by-process");
            if (logs.GetHistory("ownership-probe", 1).All(entry => entry.Message != "still-owned-by-process"))
                throw new Exception("HTTP container disposed the process-owned log hub.");
            using var rebound = new TcpListener(IPAddress.Loopback, new Uri(origin).Port);
            rebound.Start();
        }
        finally
        {
            if (plugins is not null) await plugins.BeginShutdownAsync();
            if (adapters is not null) await adapters.StopForShutdownAsync();
            Directory.Delete(root, true);
        }

        Console.WriteLine(
            "HTTP DI lifecycle, disabled listener, startup failure recovery and live TOML token rotation verification passed.");
    }
}