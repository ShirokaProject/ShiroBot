using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using ShiroBot.Adapters;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting;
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
using ShiroBot.Plugins.Marketplace;
using ShiroBot.SDK.Plugin;
using ShiroBot.Update;

namespace ShiroBot.Verification;

internal static class UpdateIntegration
{
    private static readonly JsonSerializerOptions ReportJsonOptions = new() { WriteIndented = true };

    private const string PluginId = "update-probe.plugin";
    private const string AdapterId = "update-probe.adapter";
    private static Assembly? _pinnedAdapter;

    private sealed class ReleaseFixtureState
    {
        public string Package { get; set; } = "v2.zip";
    }

    public static async Task RunAsync(string fixtureDirectory)
    {
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.UpdateIntegration", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var report = new List<object>();
        var packages = Path.Combine(root, "packages");
        Directory.CreateDirectory(packages);
        foreach (var version in new[] { 1, 2 })
            MakePackage(Path.Combine(fixtureDirectory, $"v{version}", "ShiroBot.UpdateProbe.dll"),
                Path.Combine(packages, $"v{version}.zip"), version);
        MakePackage(Path.Combine(fixtureDirectory, "v2", "ShiroBot.UpdateProbe.dll"),
            Path.Combine(packages, "broken.zip"), 2, true);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var releases = builder.Build();
        var releaseOrigin = $"http://127.0.0.1:{FreePort()}";
        releases.Urls.Add(releaseOrigin);
        var release = new ReleaseFixtureState();
        // The fixture deliberately switches the current release asset between completed requests.
        releases.MapGet("/github/repos/update-integration/{component}/releases/latest", (string component) =>
            Results.Ok(new
            {
                tag_name = "v2.0.0", name = $"Integration {component} v2", html_url = releaseOrigin + "/release/v2",
                body = "Controlled update fixture",
                assets = new[]
                {
                    new
                    {
                        name = release.Package, browser_download_url = releaseOrigin + "/packages/" + release.Package
                    }
                }
            }));
        releases.MapGet("/packages/{name}",
            (string name) => Results.File(Path.Combine(packages, Path.GetFileName(name)), "application/zip"));
        // Model a CDN that still serves v1 at the branch URL after the market publishes v2.
        string? marketVersion = "2.0.0";
        var refreshKeys = new HashSet<string>();
        releases.MapGet("/market/{kind}", (HttpRequest request, string kind) =>
        {
            var version = "1.0.0";
            if (request.Query.TryGetValue("refresh", out var key))
            {
                if (string.IsNullOrEmpty(key) || !refreshKeys.Add(key.ToString()) ||
                    !request.Headers.CacheControl.ToString().Contains("no-cache")) return Results.BadRequest();
                if (marketVersion is null) return Results.StatusCode(502);
                version = marketVersion;
            }
            var item = new
            {
                id = kind == "plugins" ? PluginId : AdapterId,
                release = new { version, asset = new { url = releaseOrigin + "/packages/v2.zip", name = "v2.zip" } }
            };
            return Results.Ok(new Dictionary<string, object> { [kind] = new[] { item } });
        });
        await releases.StartAsync();
        var originalHttp = Updater.HttpClient;
        using var releaseHttp = new HttpClient(new ReleaseRedirectHandler(releaseOrigin));
        Updater.HttpClient = releaseHttp;
        Updater.Initialize((_, _, _, _) => Task.CompletedTask);
        Console.WriteLine($"Integration artifacts: {root}");
        try
        {
            await Scenario("market-refresh", async host =>
            {
                foreach (var kind in new[] { "plugins", "adapters" })
                {
                    var command = kind == "plugins" ? "plugin" : "adapter";
                    var endpoint = $"{command}-market/{kind}";
                    async Task AssertVersionAsync(string expected, bool refresh = false)
                    {
                        using var response = await host.Client.GetAsync(endpoint + (refresh ? "?refresh=1" : ""));
                        response.EnsureSuccessStatusCode();
                        var catalog = await response.Content.ReadFromJsonAsync<JsonElement>();
                        Check(response.Headers.CacheControl?.NoStore == true &&
                              catalog.GetProperty(kind)[0].GetProperty("release").GetProperty("version").GetString() == expected,
                            $"{kind} did not return {expected} or allowed the browser to cache the check.");
                    }

                    await AssertVersionAsync("1.0.0");
                    await AssertVersionAsync("2.0.0", refresh: true);
                    marketVersion = "2.1.0";
                    await AssertVersionAsync("2.0.0");
                    await AssertVersionAsync("2.1.0", refresh: true);
                    marketVersion = "2.2.0";
                    if (kind == "plugins") await host.ConsolePluginUpdateAsync(command, "refresh");
                    else await host.HttpServices.GetRequiredService<AdapterCommands>().HandleAsync([command, "refresh"]);
                    await AssertVersionAsync("2.2.0");
                    marketVersion = null;
                    using var failure = await host.Client.GetAsync(endpoint + "?refresh=1");
                    Check(failure.StatusCode == HttpStatusCode.ServiceUnavailable, "Refresh hid an upstream failure");
                    await AssertVersionAsync("2.2.0");
                    marketVersion = "2.0.0";
                }
                return new { bypassed_cdn = true, shared_with_console = true, preserved_cache_after_failure = true };
            });
            await Scenario("plugin-dll-upload", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                host.AssertPluginVersion("1.0.0");
                return new { dll_uploaded = true, preview_confirmed = true, running_version = "1.0.0" };
            });
            await Scenario("adapter-dll-upload", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                host.AssertAdapterVersion("1.0.0");
                return new { dll_uploaded = true, preview_confirmed = true, running_version = "1.0.0" };
            });
            await Scenario("console-adapter-lifecycle", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                var command = host.HttpServices.GetRequiredService<AdapterCommands>();
                var created = await RunCommand("adapter", "create", AdapterId, "console-work");
                Check(created.Contains("已创建停用实例", StringComparison.Ordinal), "Console create failed: " + created);
                var work = host.AdapterPackages.GetInstance("console-work")!;
                Check(!work.Enabled && host.Adapters.LoadedIds.SequenceEqual([AdapterId]),
                    "Creating an instance unexpectedly started it or affected a sibling");
                AdapterInstanceStore.Update(work.ConfigPath, work.Id, item => item.Config["bot"] = "console-config");
                var duplicate = await RunCommand("adapter", "create", AdapterId, work.Id);
                Check(duplicate.StartsWith("Adapter 操作失败:", StringComparison.Ordinal),
                    "Duplicate create was not reported as a command error");
                Check(await RunCommand("adapter", "config", work.Id) == work.ConfigPath,
                    "Console config resolved a different path");
                var started = await RunCommand("adapter", "start", work.Id);
                Check(started.StartsWith("已启动 Adapter:", StringComparison.Ordinal) &&
                      host.Adapters.LoadedIds.Count == 2 && host.AdapterPackages.GetInstance(work.Id)!.Enabled,
                    "Console start failed or a prior failure held the mutation gate: " + started);
                var reloaded = await RunCommand("adapter", "reload", work.Id);
                Check(reloaded.StartsWith("已重载 Adapter:", StringComparison.Ordinal) &&
                      host.Adapters.LoadedIds.Count == 2 &&
                      AdapterInstanceStore.GetConfig(work.ConfigPath, work.Id)["bot"] is "console-config",
                    "Console reload lost an instance or its configuration: " + reloaded);
                var stopped = await RunCommand("adapter", "stop", work.Id);
                Check(stopped.StartsWith("已停止 Adapter:", StringComparison.Ordinal) &&
                      host.Adapters.LoadedIds.SequenceEqual([AdapterId]) &&
                      !host.AdapterPackages.GetInstance(work.Id)!.Enabled, "Console stop affected a sibling: " + stopped);
                var removed = await RunCommand("adapter", "remove", work.Id);
                Check(removed.StartsWith("已删除 Adapter 实例:", StringComparison.Ordinal) &&
                      host.AdapterPackages.GetInstance(work.Id) is null &&
                      host.Adapters.LoadedIds.SequenceEqual([AdapterId]), "Console remove failed: " + removed);
                return new { create_start_reload_stop_remove = true, configs_preserved = true,
                    sibling_unchanged = true, failure_releases_gate = true };

                Task<string> RunCommand(params string[] arguments) =>
                    command.HandleAsync(arguments);
            });
            await Scenario("console-api-token", async host =>
            {
                var token = "console-" + Guid.NewGuid().ToString("N");
                host.Commands.HandleApiCommand(["api", "token", token]);
                var persisted = await new ConfigManager(Path.Combine(host.Root, "config.toml")).LoadCoreConfig();
                Check(persisted.Api.Token == token, "Console token saved to a different config file");
                using var rejected = await host.Client.GetAsync("auth");
                Check(rejected.StatusCode == HttpStatusCode.Unauthorized, "Old API token remained accepted");
                host.Client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", token);
                using var accepted = await host.Client.GetAsync("auth");
                Check(accepted.IsSuccessStatusCode, "Console token did not update the running HTTP host");
                return new { configured_path_preserved = true, live_token_updated = true };
            });
            await Scenario("same-platform-adapters", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "second", "ShiroBot.UpdateProbe.dll"));
                var loaded = host.Adapters.GetSnapshot();
                Check(loaded.Count == 2 && loaded.All(adapter => adapter is { Loaded: true, Platform: "update-probe" }),
                    "Two different adapter IDs on the same platform did not load simultaneously");
                await host.Adapters.StopByIdAsync("update-probe.second-adapter");
                Check(host.Adapters.LoadedIds.SequenceEqual([AdapterId]),
                    "Stopping one adapter affected the other instance");
                return new { same_platform_loaded = true, separate_ids = true, independent_stop = true };
            });
            await Scenario("same-dll-multiple-configs", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-work", name = "Work bot" });
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-work" }, true);
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "../escape" }, true);
                var instances = host.AdapterPackages.ListInstances();
                Check(instances.Count == 2 && instances.Select(item => item.AssemblyPath).Distinct().Count() == 1,
                    "Instances must share exactly one installed DLL");
                Check(instances.Select(item => item.ConfigPath).Distinct().Count() == 1,
                    "Instances must use one package config");
                foreach (var instance in instances)
                    AdapterInstanceStore.Update(instance.ConfigPath, instance.Id,
                        item => item.Config["bot"] = instance.Id);
                await host.PostAsync("/adapters/probe-work/start", new { });
                Check(host.Adapters.LoadedIds.Count == 2, "Same DLL instances did not load together");
                var workAssembly = host.Adapters.GetLoadedAssembly("probe-work");
                Check(
                    workAssembly is not null &&
                    !ReferenceEquals(workAssembly, host.Adapters.GetLoadedAssembly(AdapterId)),
                    "Instances must have separate collectible assembly contexts/static state");
                // Release references held by the async state machine before collectible-assembly or memory-retention checks.
                // ReSharper disable once RedundantAssignment
                workAssembly = null;
                using var configResponse = await host.Client.GetAsync("adapters/probe-work/config");
                var config = await configResponse.Content.ReadFromJsonAsync<JsonElement>();
                Check(config.GetProperty("config").GetProperty("bot").GetString() == "probe-work",
                    "HTTP config read selected another instance");
                using var patchResponse = await host.Client.PatchAsJsonAsync("adapters/probe-work/config",
                    new { config = new { bot = "changed" } });
                Check(patchResponse.IsSuccessStatusCode, "HTTP instance config patch failed");
                Check(
                    (await File.ReadAllTextAsync(host.AdapterPackages.GetInstance(AdapterId)!.ConfigPath)).Contains(
                        AdapterId), "Config edit changed another bot");
                await host.PostAsync("/adapters/probe-work/reload", new { });
                await host.PostAsync("/adapters/probe-work/stop", new { });
                Check(host.Adapters.LoadedIds.SequenceEqual([AdapterId]), "Instance stop affected sibling");
                await host.PostAsync("/adapters/probe-work/start", new { });
                using var deleteDefault = await host.Client.DeleteAsync($"adapters/{AdapterId}");
                Check(deleteDefault.IsSuccessStatusCode, "Deleting default instance failed");
                Check(
                    host.Adapters.LoadedIds.SequenceEqual(["probe-work"]) &&
                    host.AdapterPackages.Get(AdapterId) is not null,
                    "Deleting default instance deleted a sibling's shared DLL");
                var reloadedRegistry = new AdapterPackageManager(Path.Combine(host.Root, "adapters"));
                Check(reloadedRegistry.ListInstances().Single().Id == "probe-work",
                    "Restart revived deleted default instance");
                using var deleteLast = await host.Client.DeleteAsync("adapters/probe-work");
                Check(
                    deleteLast.IsSuccessStatusCode && host.AdapterPackages.List().Count == 1 &&
                    host.AdapterPackages.ListInstances().Count == 0,
                    "Deleting final instance removed its shared package");
                return new
                {
                    shared_dll = true, independent_config = true, separate_load_contexts = true, http_config = true,
                    independent_start_stop_reload_delete = true, persisted_instances = true
                };
            });
            await Scenario("package-config-instance-management", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                await host.Adapters.StopAsync();
                var path = host.AdapterPackages.GetInstance(AdapterId)!.ConfigPath;
                var corePath = Path.Combine(host.Root, "config.toml");
                var originalCore = await File.ReadAllTextAsync(corePath);
                await File.AppendAllTextAsync(path, "\n# keep package comment\n");
                AdapterInstanceStore.Write(path,
                [
                    new PackageAdapterInstance
                    {
                        Id = "config-work", Enabled = true,
                        Config = new Dictionary<string, object?> { ["bot"] = "work" }
                    },
                    new PackageAdapterInstance
                        { Id = "config-home", Config = new Dictionary<string, object?> { ["bot"] = "home" } }
                ]);
                foreach (var instance in host.AdapterPackages.ListInstances().Where(item => item.Enabled))
                    await host.Adapters.LoadInstanceAsync(instance);
                Check(host.Adapters.LoadedIds.SequenceEqual(["config-work"]), "Package enabled flags were ignored");
                await host.PostAsync("/adapters/config-work/stop", new { });
                Check(!AdapterInstanceStore.Read(path).Single(item => item.Id == "config-work").Enabled,
                    "WebUI did not update package config");
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "config-new" });
                Check(AdapterInstanceStore.Read(path).Count == 3, "WebUI create did not write package config");
                Check(
                    await File.ReadAllTextAsync(corePath) == originalCore &&
                    (await File.ReadAllTextAsync(path)).Contains("# keep package comment"),
                    "Instance management changed unrelated settings");
                var original = await File.ReadAllTextAsync(path);
                AdapterInstanceStore.Write(path,
                    [new PackageAdapterInstance { Id = "duplicate" }, new PackageAdapterInstance { Id = "DUPLICATE" }]);
                try
                {
                    host.AdapterPackages.ListInstances();
                    throw new Exception("Duplicate package IDs accepted");
                }
                catch (InvalidOperationException)
                {
                }
                finally
                {
                    await File.WriteAllTextAsync(path, original);
                }

                return new
                {
                    package_toml = true, no_default = true, web_and_file_share_state = true, duplicate_validation = true
                };
            });
            await Scenario("package-switch-main-protocols", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                var corePath = Path.Combine(host.Root, "config.toml");
                var instance = host.AdapterPackages.GetInstance(AdapterId)!;
                var instanceConfig = await File.ReadAllTextAsync(instance.ConfigPath);
                await host.PostAsync($"/adapter-packages/{AdapterId}/stop", new { });
                Check(!host.AdapterPackages.IsPackageEnabled(host.AdapterPackages.Get(AdapterId)!) &&
                      !host.Adapters.LoadedIds.Contains(AdapterId),
                    "Package stop did not remove protocols or stop the instance");
                Check(
                    await File.ReadAllTextAsync(instance.ConfigPath) == instanceConfig &&
                    host.AdapterPackages.GetInstance(AdapterId)!.Enabled,
                    "Package stop altered instance configuration/switch");
                await host.PostAsync($"/adapter-packages/{AdapterId}/start", new { });
                Check(
                    (await File.ReadAllTextAsync(corePath)).Contains(AdapterId) &&
                    host.Adapters.LoadedIds.Contains(AdapterId),
                    "Package start did not persist protocols and load the enabled instance");
                Check(
                    new AdapterPackageManager(Path.Combine(host.Root, "adapters"), corePath).GetInstance(AdapterId)!
                        .Active,
                    "Reloaded configuration lost package/instance switches");
                return new { protocols_authoritative = true, instance_config_preserved = true, http_start_stop = true };
            });
            await Scenario("legacy-instance-state-ignored", async host =>
            {
                await host.InstallOldAsync("adapters",
                    Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"));
                await host.Adapters.StopAsync();
                var path = host.AdapterPackages.GetInstance(AdapterId)!.ConfigPath;
                await File.WriteAllTextAsync(path, "bot = \"legacy-default\"\n");
                var directory = Path.Combine(host.Root, "adapters", ".instances", "legacy-extra");
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(Path.Combine(directory, "config.toml"), "bot = \"legacy-extra\"\n");
                var corePath = Path.Combine(host.Root, "config.toml");
                new ConfigManager(corePath).ReplaceConfigValue(corePath, "adapter_instances", new List<object>
                {
                    new Dictionary<string, object?>
                        { ["id"] = AdapterId, ["package_id"] = AdapterId, ["enabled"] = true },
                    new Dictionary<string, object?>
                        { ["id"] = "legacy-extra", ["package_id"] = AdapterId, ["enabled"] = false }
                });
                var originalCore = await File.ReadAllTextAsync(corePath);
                host.AdapterPackages.InitializeInstances();
                Check(
                    host.AdapterPackages.ListInstances().Count == 1 &&
                    await File.ReadAllTextAsync(corePath) == originalCore,
                    "Legacy registry affected instances or was migrated");
                Check(!host.AdapterPackages.ListInstances().Single().Enabled &&
                      AdapterInstanceStore.GetConfig(path, AdapterId)["bot"]?.ToString() == "legacy-default",
                    "Current instance config was altered");
                return new { legacy_registry_ignored = true, current_config_preserved = true };
            });
            await Scenario("multi-instance-package-update", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-home" });
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-disabled" });
                foreach (var instance in host.AdapterPackages.ListInstances())
                    AdapterInstanceStore.Update(instance.ConfigPath, instance.Id,
                        item => item.Config["bot"] = instance.Id);
                await host.PostAsync("/adapters/probe-home/start", new { });
                var response = await host.UpdateAdapterAsync();
                Check(!response.TryGetProperty("pending_restart", out var pending) || !pending.GetBoolean(),
                    "Multi-instance update unexpectedly staged");
                Check(
                    host.Adapters.GetSnapshot().Count == 2 && host.Adapters.GetSnapshot()
                        .All(item => item is { Loaded: true, Version: "2.0.0" }),
                    "Package update did not replace every running instance: " +
                    JsonSerializer.Serialize(host.Adapters.GetSnapshot()) + " response=" + response);
                Check(!host.AdapterPackages.GetInstance("probe-disabled")!.Enabled,
                    "Update enabled an inactive instance");
                foreach (var instance in host.AdapterPackages.ListInstances())
                    Check((await File.ReadAllTextAsync(instance.ConfigPath)).Contains(instance.Id),
                        "Package update lost an instance config");
                await host.PostAsync($"/adapters/{AdapterId}/stop", new { });
                await host.UpdateAdapterAsync();
                Check(
                    !host.AdapterPackages.GetInstance(AdapterId)!.Enabled &&
                    !host.Adapters.LoadedIds.Contains(AdapterId),
                    "Updating an enabled sibling re-enabled the stopped default instance");
                await host.Adapters.StopForShutdownAsync();
                var registry = new AdapterPackageManager(Path.Combine(host.Root, "adapters"));
                foreach (var instance in registry.ListInstances().Where(item => item.Enabled))
                    await host.Adapters.LoadInstanceAsync(instance);
                Check(host.Adapters.LoadedIds.SequenceEqual(["probe-home"]),
                    "Restart did not preserve per-instance enabled flags");
                return new
                {
                    all_running_instances_updated = true, configs_preserved = true, disabled_instances_preserved = true,
                    restart_persistence = true
                };
            });
            await Scenario("plugin-http", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                host.AssertPluginVersion("1.0.0");
                host.SeedUserFiles("plugins", PluginId);
                var oldAssembly = host.Plugins.GetLoadedPluginSnapshot().Single().PluginAssembly;
                using var beforeConfig = await host.Client.GetAsync($"plugins/{PluginId}/config");
                var before = await beforeConfig.Content.ReadFromJsonAsync<JsonElement>();
                Check(
                    before.GetProperty("schema").EnumerateArray()
                        .All(field => field.GetProperty("key").GetString() != "cookie"),
                    "Old plugin unexpectedly exposes new config field");
                var response = await host.PostAsync($"/plugins/{PluginId}/update", new { });
                Check(!response.TryGetProperty("pending_restart", out var pending) || !pending.GetBoolean(),
                    "Normal plugin update unexpectedly staged");
                host.AssertPluginVersion("2.0.0");
                host.AssertPackage("plugins", PluginId);
                using var afterConfig = await host.Client.GetAsync($"plugins/{PluginId}/config");
                var after = await afterConfig.Content.ReadFromJsonAsync<JsonElement>();
                Check(
                    after.GetProperty("schema").EnumerateArray()
                        .Any(field => field.GetProperty("key").GetString() == "cookie"),
                    "Hot update retained old plugin config schema");
                GC.KeepAlive(oldAssembly);
                var latest = await host.PostAsync($"/plugins/{PluginId}/update", new { });
                Check(latest.GetProperty("message").GetString()!.Contains("最新版本"),
                    "Second plugin update was not a no-op");
                return new
                {
                    from = "1.0.0", to = "2.0.0", hot_replaced = true, config_and_data_preserved = true,
                    already_latest = true
                };
            });
            await Scenario("owner-update-commands", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                var config = host.HttpServices.GetRequiredService<CoreConfig>();
                var bot = host.HttpServices.GetRequiredService<BotContext>();
                var adapter = new VerificationAdapter("qq");
                bot.RegisterAdapter(adapter, "main");
                bot.UpdateOwnerList(["main:owner"]);
                config.OwnerNotifications = false;
                config.HostUpdateRepository = "update-integration/host";
                config.Update = new UpdateConfig { OwnerCommands = true, RestartOnPending = false };
                host.Dispatcher.MarkInitialPluginsReady();
                using var scheduler = host.HttpServices.GetRequiredService<HostUpdates>().StartScheduler();
                await CommandAsync("#更新");
                host.AssertPluginVersion("1.0.0");
                host.AssertAdapterVersion("1.0.0");
                await CommandAsync("#更新插件");
                Check(adapter.MessageService.Messages[^1].Contains("大版本"), "Major-version guard was ignored");
                config.Update.SkipMajor = false;
                config.Update.Plugins = config.Update.Adapters = true;
                host.HttpServices.GetRequiredService<HostUpdateResume>().BeginHostUpdate("0.0.1",
                    HostSelfUpdater.CurrentVersion, requestedBy: new("main", "owner"));
                await host.HttpServices.GetRequiredService<AutoUpdateRunner>().ResumeAsync(CancellationToken.None);
                host.AssertPluginVersion("1.0.0");
                host.AssertAdapterVersion("1.0.0");
                config.Update.Plugins = config.Update.Adapters = false;
                config.Update.ExcludePlugins = [PluginId];
                config.Update.ExcludeAdapters = [AdapterId];
                await CommandAsync("#更新插件");
                host.AssertPluginVersion("1.0.0");
                host.AssertAdapterVersion("1.0.0");
                config.Update.ExcludePlugins = config.Update.ExcludeAdapters = [];
                await CommandAsync("#更新插件");
                host.AssertPluginVersion("2.0.0");
                host.AssertAdapterVersion("2.0.0");
                var result = adapter.MessageService.Messages[^1];
                Check(result.Contains(PluginId) && result.Contains(AdapterId), "Incomplete command response: " + result);
                return new { host_only = true, policies_applied = true, updated_both = true };

                async Task CommandAsync(string command)
                {
                    await host.Dispatcher.PublishAsync(OwnerUpdateCommandVerification.Message(command));
                    await OwnerUpdateCommandVerification.WaitForIdleAsync(scheduler);
                }
            });
            await Scenario("plugin-console", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                // Reproduce unchanged size/timestamp metadata-cache collisions deterministically.
                var entryPath = host.Plugins.GetLoadedPluginSnapshot().Single().AssemblyPath;
                await using (var updatedPackage =
                             await ZipFile.OpenReadAsync(Path.Combine(packages, "v2.zip"), CancellationToken.None))
                {
                    var updatedEntry = updatedPackage.Entries.Single(entry => entry.Name == "ShiroBot.UpdateProbe.dll");
                    Check(new FileInfo(entryPath).Length == updatedEntry.Length,
                        "Probe versions must have equal file length");
                    File.SetLastWriteTimeUtc(entryPath, updatedEntry.LastWriteTime.UtcDateTime);
                }

                Check(host.Plugins.TryProbePluginInfoFile(entryPath)?.Version == "1.0.0",
                    "Old metadata was not cached");
                host.SeedUserFiles("plugins", PluginId);
                var check = await host.ConsolePluginUpdateAsync("plugin", "update", "check");
                Check(check.Contains("1.0.0 -> 2.0.0"), "Console check did not find v2: " + check);
                var pending = Updater.GetPendingUpdates().Single(item => item.Name == PluginId);
                var confirm = await host.ConsolePluginUpdateAsync("plugin", "update", "confirm", pending.Id);
                Check(!confirm.Contains("失败"), "Console confirm failed: " + confirm);
                host.AssertPluginVersion("2.0.0");
                host.AssertPackage("plugins", PluginId);
                return new
                {
                    from = "1.0.0", to = "2.0.0", checked_and_confirmed = true, config_and_data_preserved = true
                };
            });
            await Scenario("plugin-staged", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                host.SeedUserFiles("plugins", PluginId);
                var blocker = Path.Combine(host.Root, "plugins", PluginId, "hold-unload");
                await File.WriteAllTextAsync(blocker, "hold");
                var response = await host.PostAsync($"/plugins/{PluginId}/update", new { });
                Check(response.GetProperty("pending_restart").GetBoolean(), "Unload failure did not stage the plugin");
                host.AssertPluginVersion("1.0.0");
                Check(StagedComponentUpdates.HasStaged(Path.Combine(host.Root, "plugins"), PluginId),
                    "Missing staged plugin");
                File.Delete(blocker);
                await host.Plugins.UnloadAllAsync(host.Dispatcher);
                var applied = StagedComponentUpdates.ApplyStaged(Path.Combine(host.Root, "plugins"));
                Check(applied.Applied.Contains(PluginId) && applied.Failed.Count == 0,
                    "Startup could not apply staged plugin");
                await host.Plugins.ScheduleLoadPluginByName(host.Dispatcher, host.Policy, PluginId);
                host.AssertPluginVersion("2.0.0");
                host.AssertPackage("plugins", PluginId);
                return new { pending_restart = true, old_version_kept = true, startup_version = "2.0.0" };
            });
            await Scenario("plugin-delete-staged-update", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                var pluginRoot = Path.Combine(host.Root, "plugins");
                var pluginFolder = Path.Combine(pluginRoot, PluginId);
                var blocker = Path.Combine(pluginFolder, "hold-unload");
                await File.WriteAllTextAsync(blocker, "hold");
                var staged = await host.PostAsync($"/plugins/{PluginId}/update", new { });
                Check(staged.GetProperty("pending_restart").GetBoolean(), "Expected a staged update before deletion");
                File.Delete(blocker);
                var deleted = await host.PostAsync($"/plugins/{PluginId}/delete", new { });
                Check(!deleted.TryGetProperty("pending_restart", out var pending) || !pending.GetBoolean(),
                    "An available plugin was not immediately deleted");
                Check(!Directory.Exists(pluginFolder) && !StagedComponentUpdates.HasStaged(pluginRoot, PluginId),
                    "Deleted plugin or old staged update still exists");
                StagedComponentUpdates.ApplyStagedDeletions(pluginRoot);
                StagedComponentUpdates.ApplyStaged(pluginRoot);
                Check(!Directory.Exists(pluginFolder), "Startup resurrected the deleted plugin");
                return new
                {
                    immediately_deleted = true, staged_update_cleared = true, not_reinstalled_at_startup = true
                };
            });
            await Scenario("plugin-update-rollback", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                host.SeedUserFiles("plugins", PluginId);
                var pluginFolder = Path.Combine(host.Root, "plugins", PluginId);
                var blocker = Path.Combine(pluginFolder, "fail-load-2.0.0");
                await File.WriteAllTextAsync(blocker, "fail");
                var failed = await host.PostAsync($"/plugins/{PluginId}/update", new { }, true);
                Check(failed.GetProperty("message").GetString()!.Contains("已恢复并重新加载旧版本"),
                    "A new version that failed to load was not rolled back: " + failed);
                host.AssertPluginVersion("1.0.0");
                Check(!Directory.EnumerateFiles(pluginFolder, "*.shirobot-old", SearchOption.AllDirectories).Any() &&
                      !StagedComponentUpdates.HasStaged(Path.Combine(host.Root, "plugins"), PluginId),
                    "Rollback left backup or staged files behind");
                // The plugin stays updatable: the same release installs once it can load.
                File.Delete(blocker);
                await host.PostAsync($"/plugins/{PluginId}/update", new { });
                host.AssertPluginVersion("2.0.0");
                host.AssertPackage("plugins", PluginId);
                return new { failed_version_rolled_back = true, old_version_running = true, retry_updated = true };
            });
            await Scenario("plugin-delete-failed-unload", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                var pluginRoot = Path.Combine(host.Root, "plugins");
                var pluginFolder = Path.Combine(pluginRoot, PluginId);
                await File.WriteAllTextAsync(Path.Combine(pluginFolder, "hold-unload"), "hold");
                var deleted = await host.PostAsync($"/plugins/{PluginId}/delete", new { });
                Check(!deleted.TryGetProperty("pending_delete", out var pending) || !pending.GetBoolean(),
                    "A plugin whose OnUnload threw was not deleted right away");
                Check(!Directory.Exists(pluginFolder) && !StagedComponentUpdates.HasStaged(pluginRoot, PluginId) &&
                      host.Plugins.GetLoadedPluginSnapshot().Count == 0,
                    "A plugin whose OnUnload threw left files, a deletion marker or a loaded instance");
                return new { unload_threw = true, immediately_deleted = true };
            });
            await Scenario("plugin-pending-delete", async host =>
            {
                await host.InstallOldAsync("plugins", Path.Combine(packages, "v1.zip"));
                var pluginRoot = Path.Combine(host.Root, "plugins");
                var pluginFolder = Path.Combine(pluginRoot, PluginId);
                await File.WriteAllTextAsync(Path.Combine(pluginFolder, "hold-unload"), "hold");
                await host.PostAsync($"/plugins/{PluginId}/update", new { });
                var requestId =
                    await Updater.RequestPluginUpdateAsync(new PluginUpdateRequest(PluginId, "1.0.0", "2.0.0"));
                // Code that is still running when the host stops waiting: its files stay until the restart.
                await File.WriteAllTextAsync(Path.Combine(pluginFolder, "hang-unload"), "hang");
                var deleted = await host.PostAsync($"/plugins/{PluginId}/delete", new { });
                Check(
                    deleted.GetProperty("pending_delete").GetBoolean() &&
                    deleted.GetProperty("pending_restart").GetBoolean(),
                    "Timed-out unload did not return deferred deletion");
                Check(Directory.Exists(pluginFolder) && StagedComponentUpdates.HasStagedDeletion(pluginRoot, PluginId),
                    "Deferred deletion was not persisted");
                Check(Updater.GetPendingUpdates().All(request => request.Id != requestId),
                    "Deleting a plugin left its console update request pending");
                // Its files are still there, but for the host the plugin is gone: not listed, not found by
                // name or path, skipped by the startup scan and never loaded again.
                var entryPath = Path.Combine(pluginFolder, "ShiroBot.UpdateProbe.dll");
                using (var listed = await host.Client.GetAsync("plugins/list"))
                    Check(!(await listed.Content.ReadAsStringAsync()).Contains(PluginId, StringComparison.Ordinal),
                        "A plugin waiting for deletion is still listed");
                Check(File.Exists(entryPath) && !PluginManager.EnumeratePluginEntryAssemblies(pluginRoot).Any() &&
                      host.Plugins.ResolvePluginLoadCandidates(pluginRoot, PluginId).Count == 0 &&
                      host.Plugins.ResolvePluginLoadCandidates(pluginRoot, entryPath).Count == 0,
                    "A plugin waiting for deletion can still be found for loading");
                await host.Plugins.ScheduleLoadPluginByName(host.Dispatcher, host.Policy, entryPath);
                await host.Plugins.LoadPluginBatchAsync([entryPath], host.Dispatcher, host.Policy);
                Check(host.Plugins.GetLoadedPluginSnapshot().Count == 0, "A plugin waiting for deletion was loaded again");
                await host.PostAsync($"/plugins/{PluginId}/enable", new { }, true);
                var again = await host.PostAsync($"/plugins/{PluginId}/delete", new { });
                Check(again.GetProperty("pending_delete").GetBoolean(), "Repeating a deferred deletion failed");
                var updates = StagedComponentUpdates.ApplyStaged(pluginRoot);
                Check(updates.Applied.Count == 0 && updates.Failed.Count == 0, "An update ran over a pending deletion");
                // A reinstall cannot replace the deletion marker with a fresh package.
                using (var content = new MultipartFormDataContent())
                {
                    content.Add(new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(packages, "v2.zip"))),
                        "file", "v2.zip");
                    using var uploadResponse = await host.Client.PostAsync("plugins/upload", content);
                    var preview = JsonDocument.Parse(await uploadResponse.Content.ReadAsStringAsync()).RootElement
                        .Clone();
                    await host.PostAsync($"/plugins/upload/{preview.GetProperty("upload_id").GetString()}/confirm",
                        new { replace = true, enable = true }, true);
                }

                var applied = StagedComponentUpdates.ApplyStagedDeletions(pluginRoot);
                Check(applied.Applied.Contains(PluginId) && applied.Failed.Count == 0,
                    "Startup did not complete deferred deletion");
                Check(!Directory.Exists(pluginFolder) && !StagedComponentUpdates.HasStaged(pluginRoot, PluginId),
                    "Deferred deletion left installed or staged files");
                StagedComponentUpdates.ApplyStaged(pluginRoot);
                Check(!Directory.Exists(pluginFolder), "Pending deletion resurrected a staged update");
                return new
                {
                    pending_delete = true, old_update_cancelled = true, hidden_and_never_reloaded = true,
                    reinstall_blocked = true, deleted_at_startup = true
                };
            });
            await Scenario("adapter-http", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                host.AssertAdapterVersion("1.0.0");
                host.SeedUserFiles("adapters", AdapterId);
                var response = await host.UpdateAdapterAsync();
                Check(!response.TryGetProperty("pending_restart", out var pending) || !pending.GetBoolean(),
                    "Normal adapter update unexpectedly staged");
                host.AssertAdapterVersion("2.0.0");
                host.AssertPackage("adapters", AdapterId);
                return new { from = "1.0.0", to = "2.0.0", hot_replaced = true, config_and_data_preserved = true };
            });
            await Scenario("adapter-stop-restart-prompt", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                JsonElement response;
                try
                {
                    response = await host.PostAsync($"/adapters/{AdapterId}/stop", new { }, true);
                }
                finally
                {
                    _pinnedAdapter = null;
                }

                Check(!response.GetProperty("ok").GetBoolean() && response.GetProperty("restartRequired").GetBoolean(),
                    "A stopped adapter with a pinned assembly did not request the restart dialog");
                return new { stopped = true, restart_dialog_required = true };
            });
            await Scenario("adapter-delete-stale-state", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                try
                {
                    await host.PostAsync($"/adapters/{AdapterId}/stop", new { }, true);
                }
                finally
                {
                    _pinnedAdapter = null;
                }

                Check(
                    host.Adapters.GetSnapshot().Any(item =>
                        item is { Id: AdapterId, Error: not null, RestartRequired: true }),
                    "Missing stale pending-restart adapter error fixture");
                // Reproduce a package already deleted while the unload error remains.
                host.AdapterPackages.Uninstall(AdapterId);
                using var deleted = await host.Client.DeleteAsync($"adapters/{AdapterId}");
                Check(deleted.IsSuccessStatusCode, "Deleting an already absent package failed");
                Check(host.Adapters.GetSnapshot().All(item => item.Id != AdapterId),
                    "Deleted adapter remained as an error-only ghost");
                using var repeated = await host.Client.DeleteAsync($"adapters/{AdapterId}");
                Check(repeated.IsSuccessStatusCode, "Repeated adapter deletion was not idempotent");
                return new { absent_package_deleted = true, stale_error_cleared = true, repeated_delete_ok = true };
            });
            await Scenario("adapter-delete-pinned", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                try
                {
                    using var deleted = await host.Client.DeleteAsync($"adapters/{AdapterId}");
                    Check(deleted.IsSuccessStatusCode, "Pinned assembly blocked deleting adapter files");
                    using var response = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
                    Check(response.RootElement.GetProperty("restartRequired").GetBoolean(),
                        "Deleted pinned adapter did not offer restart");
                    Check(
                        host.AdapterPackages.Get(AdapterId) is not null &&
                        host.AdapterPackages.GetInstance(AdapterId) is null &&
                        host.Adapters.GetSnapshot().All(item => item.Id != AdapterId),
                        "Deleted pinned adapter left installed files or ghost state");
                }
                finally
                {
                    _pinnedAdapter = null;
                }

                return new { files_deleted = true, ghost_removed = true, restart_required = true };
            });
            await Scenario("adapter-delete-failed-stop", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                var folder = Path.Combine(host.Root, "adapters", AdapterId);
                await File.WriteAllTextAsync(Path.Combine(folder, "fail-stop"), "fail");
                using var deleted = await host.Client.DeleteAsync($"adapter-packages/{AdapterId}");
                var text = await deleted.Content.ReadAsStringAsync();
                Check(deleted.IsSuccessStatusCode, "A failing StopAsync blocked deleting the adapter package: " + text);
                using var response = JsonDocument.Parse(text);
                Check(response.RootElement.GetProperty("restartRequired").GetBoolean(),
                    "Force-removed adapter did not ask for a restart");
                Check(!Directory.Exists(folder) && host.AdapterPackages.Get(AdapterId) is null &&
                      host.Adapters.LoadedIds.Count == 0 &&
                      host.Adapters.GetSnapshot().All(item => item.Id != AdapterId),
                    "Force-removed adapter left files, a loaded instance or ghost state");
                return new { stop_failed = true, package_deleted = true, restart_required = true };
            });
            if (!OperatingSystem.IsWindows())
                await Scenario("adapter-delete-deferred", async host =>
                {
                    await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                    var adapterRoot = Path.Combine(host.Root, "adapters");
                    var folder = Path.Combine(adapterRoot, AdapterId);
                    // Stands in for a file the process keeps mapped: its directory refuses removals.
                    var locked = Path.Combine(folder, "locked");
                    Directory.CreateDirectory(locked);
                    await File.WriteAllTextAsync(Path.Combine(locked, "native.so"), "in use");
                    File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    try
                    {
                        using var deleted = await host.Client.DeleteAsync($"adapter-packages/{AdapterId}");
                        var text = await deleted.Content.ReadAsStringAsync();
                        Check(deleted.IsSuccessStatusCode, "Files in use failed the adapter deletion: " + text);
                        using var response = JsonDocument.Parse(text);
                        Check(response.RootElement.GetProperty("pendingDelete").GetBoolean() &&
                              response.RootElement.GetProperty("restartRequired").GetBoolean(),
                            "Files in use did not defer the adapter deletion");
                        Check(host.AdapterPackages.Get(AdapterId) is null && host.Adapters.LoadedIds.Count == 0 &&
                              host.AdapterPackages.HasStagedDeletion(AdapterId),
                            "A package waiting for removal is still listed, loaded or not recorded");
                        using var repeated = await host.Client.DeleteAsync($"adapter-packages/{AdapterId}");
                        Check(repeated.IsSuccessStatusCode, "Repeating a deferred adapter deletion failed");
                        // Its files are still there, but for the host the package is gone: a fresh start lists
                        // no package or instance, the deletion is retried, and nothing can start it by path.
                        var entryPath = Path.Combine(folder, "ShiroBot.UpdateProbe.dll");
                        var restarted = new AdapterPackageManager(adapterRoot, Path.Combine(host.Root, "config.toml"));
                        var retried = restarted.ApplyStagedDeletions();
                        // The interrupted removal may already have taken the entry DLL; leftovers that still
                        // look like a complete adapter are the worst case.
                        File.Copy(Path.Combine(fixtureDirectory, "v1", "ShiroBot.UpdateProbe.dll"), entryPath, true);
                        Check(retried.Failed.Any(item => item.Id == AdapterId) && Directory.Exists(folder) &&
                              restarted.List().Count == 0 && restarted.ListInstances().Count == 0 &&
                              restarted.HasStagedDeletion(AdapterId),
                            "A deletion that failed again at startup brought the adapter back");
                        var startError = "";
                        try
                        {
                            await host.Adapters.LoadOneAsync(entryPath, AdapterId);
                        }
                        catch (InvalidOperationException ex)
                        {
                            startError = ex.Message;
                        }

                        host.Adapters.ForgetRemovedAdapter(AdapterId);
                        Check(startError.Contains("已登记删除") && host.Adapters.LoadedIds.Count == 0,
                            "An adapter waiting for deletion was started by path: " + startError);
                        using (var listed = await host.Client.GetAsync("adapter-packages"))
                            Check(!(await listed.Content.ReadAsStringAsync()).Contains(AdapterId,
                                StringComparison.Ordinal), "An adapter waiting for deletion is still listed");
                        using var upload = new MultipartFormDataContent();
                        upload.Add(new ByteArrayContent(await File.ReadAllBytesAsync(Path.Combine(packages, "v2.zip"))),
                            "file", "v2.zip");
                        using var uploaded = await host.Client.PostAsync("adapters/upload", upload);
                        var preview = JsonDocument.Parse(await uploaded.Content.ReadAsStringAsync()).RootElement;
                        await host.PostAsync($"/adapters/upload/{preview.GetProperty("upload_id").GetString()}/confirm",
                            new { replace = true, enable = true }, true);
                    }
                    finally
                    {
                        File.SetUnixFileMode(locked,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    }

                    var applied = host.AdapterPackages.ApplyStagedDeletions();
                    Check(applied.Applied.Contains(AdapterId) && applied.Failed.Count == 0 && !Directory.Exists(folder),
                        "Startup did not finish the deferred adapter deletion");
                    return new { pending_delete = true, hidden_until_restart = true, never_restarted = true,
                        reinstall_blocked = true, deleted_at_startup = true };
                });
            await Scenario("adapter-staged", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                host.SeedUserFiles("adapters", AdapterId);
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                JsonElement response;
                try
                {
                    response = await host.UpdateAdapterAsync();
                }
                finally
                {
                    _pinnedAdapter = null;
                }

                Check(response.GetProperty("pending_restart").GetBoolean(),
                    "Pinned adapter assembly did not cause staging");
                Check(
                    host.Adapters.GetSnapshot()
                        .Any(item => item is { Id: AdapterId, Loaded: false, RestartRequired: true }),
                    "Pinned stopped adapter was restarted during staging");
                Check(host.AdapterPackages.HasStagedUpdate(AdapterId), "Missing staged adapter");
                await host.Adapters.StopForShutdownAsync();
                var applied = host.AdapterPackages.ApplyStagedUpdates();
                Check(applied.Applied.Contains(AdapterId) && applied.Failed.Count == 0,
                    "Startup could not apply staged adapter");
                await host.AssertFreshAdapterStartupAsync(1);
                host.AssertPackage("adapters", AdapterId);
                return new { pending_restart = true, stopped_instance_not_restarted = true, startup_version = "2.0.0" };
            });
            await Scenario("multi-instance-staged-update", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-staged" });
                await host.PostAsync("/adapters/probe-staged/start", new { });
                foreach (var instance in host.AdapterPackages.ListInstances())
                    AdapterInstanceStore.Update(instance.ConfigPath, instance.Id,
                        item => item.Config["bot"] = instance.Id);
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                JsonElement response;
                try
                {
                    response = await host.UpdateAdapterAsync();
                }
                finally
                {
                    _pinnedAdapter = null;
                }

                Check(response.GetProperty("pending_restart").GetBoolean(),
                    "Pinned sibling did not stage the whole package");
                Check(host.Adapters.GetSnapshot().Count(item => item is { Loaded: true, Version: "1.0.0" }) == 1 &&
                      host.Adapters.GetSnapshot()
                          .Any(item => item is { Id: AdapterId, Loaded: false, RestartRequired: true }),
                    "Staging restarted a resident instance or disrupted an unaffected sibling");
                await host.Adapters.StopForShutdownAsync();
                var applied = host.AdapterPackages.ApplyStagedUpdates();
                Check(applied.Applied.Contains(AdapterId) && applied.Failed.Count == 0,
                    "Multi-instance staged package failed to apply");
                await host.AssertFreshAdapterStartupAsync(2);
                foreach (var instance in host.AdapterPackages.ListInstances())
                    Check((await File.ReadAllTextAsync(instance.ConfigPath)).Contains(instance.Id),
                        "Staged update lost config");
                return new
                {
                    package_staged = true, unaffected_instance_kept = true, both_new_instances_restored = true,
                    configs_preserved = true
                };
            });
            await Scenario("adapter-shutdown", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                _pinnedAdapter = host.Adapters.GetLoadedAssembly(AdapterId);
                try
                {
                    var elapsed = Stopwatch.StartNew();
                    await host.Adapters.StopForShutdownAsync();
                    Check(elapsed.Elapsed < TimeSpan.FromSeconds(3),
                        "Process shutdown waited for a pinned adapter assembly");
                    Check(host.Adapters.LoadedIds.Count == 0, "Process shutdown left an adapter registered");
                    GC.KeepAlive(_pinnedAdapter);
                    return new
                    {
                        assembly_still_pinned = true, stopped_without_collection_wait = true,
                        elapsed_ms = elapsed.ElapsedMilliseconds
                    };
                }
                finally
                {
                    _pinnedAdapter = null;
                }
            });
            release.Package = "broken.zip";
            await Scenario("multi-instance-rollback", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                await host.PostAsync($"/adapters/{AdapterId}/instances", new { id = "probe-rollback" });
                await host.PostAsync("/adapters/probe-rollback/start", new { });
                var response = await host.UpdateAdapterAsync(true);
                Check(response.GetProperty("rollback").GetBoolean(), "Multi-instance failure did not report rollback");
                Check(
                    host.Adapters.GetSnapshot().Count == 2 && host.Adapters.GetSnapshot()
                        .All(item => item is { Loaded: true, Version: "1.0.0" }),
                    "Failed update did not restore every old instance");
                return new { failed_update_rolled_back = true, both_instances_restored = true };
            });
            await Scenario("adapter-rollback", async host =>
            {
                await host.InstallOldAsync("adapters", Path.Combine(packages, "v1.zip"));
                host.SeedUserFiles("adapters", AdapterId);
                var response = await host.UpdateAdapterAsync(true);
                Check(response.GetProperty("rollback").GetBoolean(), "Failed startup did not report rollback");
                host.AssertAdapterVersion("1.0.0");
                Check(host.AdapterPackages.Get(AdapterId)!.Version == "1.0.0",
                    "Failed adapter update changed installed version");
                host.AssertUserFiles("adapters", AdapterId);
                return new { requested = "2.0.0", startup_failed = true, restored_running_version = "1.0.0" };
            });
        }
        finally
        {
            Updater.HttpClient = originalHttp;
            Updater.PluginUpdateApplier = null;
            Updater.HostUpdateApplier = null;
            Updater.Initialize((_, _, _, _) => Task.CompletedTask);
            await releases.StopAsync();
            await releases.DisposeAsync();
            await File.WriteAllTextAsync(Path.Combine(root, "report.json"),
                JsonSerializer.Serialize(report, ReportJsonOptions));
        }

        Console.WriteLine($"All update integration scenarios passed. Report: {Path.Combine(root, "report.json")}");

        return;

        async Task Scenario(string name, Func<TestHost, Task<object>> test)
        {
            await using var host = await TestHost.CreateAsync(Path.Combine(root, name));
            try
            {
                var evidence = await test(host);
                report.Add(new { scenario = name, passed = true, evidence });
                Console.WriteLine($"PASS {name}: {JsonSerializer.Serialize(evidence)}");
            }
            catch (Exception ex)
            {
                report.Add(new { scenario = name, passed = false, error = ex.ToString() });
                Console.WriteLine($"FAIL {name}: {ex}");
                throw;
            }
        }
    }

    private static void MakePackage(string dll, string zip, int version, bool broken = false)
    {
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        archive.CreateEntryFromFile(dll, "payload/ShiroBot.UpdateProbe.dll");
        Write("payload/config.toml", "seed = 1\n");
        Write("payload/payload.txt", $"version-{version}");
        if (version == 1) Write("payload/old-only.txt", "removed-in-v2");
        else Write("payload/runtimes/sidecar.txt", "v2-sidecar");
        if (!broken)
        {
            return;
        }

        {
            Write("payload/fail-start", "fail");
            Write("fail-start", "fail");
        }

        return;

        void Write(string name, string value)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(value);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class ReleaseRedirectHandler(string origin) : DelegatingHandler(new HttpClientHandler())
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "api.github.com")
                request.RequestUri = new Uri(origin + "/github" + request.RequestUri.PathAndQuery);
            else if (request.RequestUri.GetLeftPart(UriPartial.Path) == AdapterMarketplaceCache.MarketplaceUrl)
                request.RequestUri = new Uri(origin + "/market/adapters" + request.RequestUri.Query);
            else if (request.RequestUri.GetLeftPart(UriPartial.Path) == PluginMarketplaceCache.MarketplaceUrl)
                request.RequestUri = new Uri(origin + "/market/plugins" + request.RequestUri.Query);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private sealed class TestHost : IAsyncDisposable
    {
        public required string Root { get; init; }
        public required PluginManager Plugins { get; init; }
        public required HostEventDispatcher Dispatcher { get; init; }
        public required AdapterManager Adapters { get; init; }
        public required AdapterPackageManager AdapterPackages { get; init; }
        public required PluginRouteConfig Policy { get; init; }
        public required HostCommandHandler Commands { get; init; }
        public required IHostedService Server { get; init; }
        public required ServiceProvider HttpServices { get; init; }
        public required HostLogHub Logs { get; init; }
        public required TemporaryFileManager TemporaryFiles { get; init; }
        public required HttpClient Client { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Server.StopAsync(CancellationToken.None);
            await HttpServices.DisposeAsync();
            await Plugins.UnloadAllAsync(Dispatcher);
            await Plugins.BeginShutdownAsync();
            await Adapters.StopForShutdownAsync();
            TemporaryFiles.Dispose();
            Logs.Dispose();
            Client.Dispose();
        }

        public static async Task<TestHost> CreateAsync(string root)
        {
            var pluginRoot = Path.Combine(root, "plugins");
            var adapterRoot = Path.Combine(root, "adapters");
            Directory.CreateDirectory(pluginRoot);
            Directory.CreateDirectory(adapterRoot);
            var origin = $"http://127.0.0.1:{FreePort()}";
            var configPath = Path.Combine(root, "config.toml");
            await File.WriteAllTextAsync(configPath, "protocols = []\nhost_update_repository = \"\"\n");
            var configManager = new ConfigManager(configPath);
            var config = new CoreConfig
                { Api = new ApiHostConfig { ListenUrls = [origin], Token = "integration-test-key" } };
            var settings = new HostConfiguration(root, configManager, config);
            var logs = new HostLogHub();
            var files = new TemporaryFileManager(settings.CacheDirectory);
            var httpServices = new ServiceCollection()
                .AddShiroBot(settings, new HostPowerControl(() => { }), logs, files)
                .AddSingleton(new MarketplaceClient(Updater.HttpClient))
                .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
            var server = httpServices.GetRequiredService<IHostedService>();
            var plugins = httpServices.GetRequiredService<PluginManager>();
            var dispatcher = httpServices.GetRequiredService<HostEventDispatcher>();
            var adapters = httpServices.GetRequiredService<AdapterManager>();
            var packages = httpServices.GetRequiredService<AdapterPackageManager>();
            var commands = httpServices.GetRequiredService<HostCommandHandler>();
            try
            {
                plugins.PluginRootPath = pluginRoot;
                plugins.EnableFileHotReload(dispatcher, config.PluginRoutes);
                httpServices.GetRequiredService<HostUpdates>().Initialize();
                await server.StartAsync(CancellationToken.None);
            }
            catch
            {
                await plugins.BeginShutdownAsync();
                await httpServices.DisposeAsync();
                files.Dispose();
                logs.Dispose();
                throw;
            }

            var client = new HttpClient
                { BaseAddress = new Uri(origin + "/api/v1/"), Timeout = TimeSpan.FromSeconds(60) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", "integration-test-key");
            return new TestHost
            {
                Root = root, Plugins = plugins, Dispatcher = dispatcher, Adapters = adapters,
                AdapterPackages = packages, Policy = config.PluginRoutes, Commands = commands, Server = server,
                HttpServices = httpServices, Logs = logs, TemporaryFiles = files, Client = client
            };
        }

        public async Task InstallOldAsync(string component, string zip)
        {
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent(await File.ReadAllBytesAsync(zip)), "file", Path.GetFileName(zip));
            var upload = await ReadAsync(await Client.PostAsync(component + "/upload", content));
            await PostAsync($"/{component}/upload/{upload.GetProperty("upload_id").GetString()}/confirm",
                new { replace = false, enable = true });
            if (component == "adapters")
            {
                var id = upload.GetProperty("adapter").GetProperty("id").GetString()!;
                Check(AdapterPackages.GetInstance(id) is null, "Install created an implicit instance");
                await PostAsync($"/adapters/{id}/instances", new { id });
                await PostAsync($"/adapters/{id}/start", new { });
            }
        }

        public async Task<JsonElement> UpdateAdapterAsync(bool expectFailure = false)
        {
            var prepared = await PostAsync("/adapters/install/github",
                new { repository = "update-integration/adapter" });
            return await PostAsync($"/adapters/upload/{prepared.GetProperty("upload_id").GetString()}/confirm",
                new { replace = true, enable = true }, expectFailure);
        }

        public async Task<JsonElement> PostAsync(string path, object body, bool expectFailure = false)
        {
            return await ReadAsync(await Client.PostAsJsonAsync(path.TrimStart('/'), body), expectFailure);
        }

        private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, bool expectFailure = false)
        {
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync();
                Check(response.IsSuccessStatusCode != expectFailure,
                    $"Unexpected HTTP {(int)response.StatusCode}: {text}");
                return JsonDocument.Parse(text).RootElement.Clone();
            }
        }

        public Task<string> ConsolePluginUpdateAsync(params string[] arguments)
        {
            return HttpServices.GetRequiredService<PluginCommands>().HandleAsync(arguments);
        }

        public void AssertPluginVersion(string version)
        {
            var loaded = Plugins.GetLoadedPluginSnapshot().Single(plugin => plugin.Name == PluginId);
            Check(loaded.Version == version, "Running plugin metadata did not match " + version);
            Check(
                File.ReadAllText(Path.Combine(Path.GetDirectoryName(loaded.AssemblyPath)!, "running-version.txt")) ==
                version,
                "Executing plugin code did not match " + version);
        }

        public void AssertAdapterVersion(string version)
        {
            Check(Adapters.GetSnapshot().Single(adapter => adapter.Id == AdapterId).Version == version,
                "Running adapter version did not match " + version + ": " +
                JsonSerializer.Serialize(Adapters.GetSnapshot()));
        }

        public async Task AssertFreshAdapterStartupAsync(int count)
        {
            // Restart uses a new manager; resident-assembly errors belong to the old process.
            var shared = new SharedAssemblyResolver();
            var models = new ModelPackageRegistry(shared);
            var context = new BotContext(null, [], [], new WebHostContext("http://127.0.0.1", false));
            var logs = new HostLogHub();
            var runtime = new HostRuntimeState(DateTimeOffset.UtcNow);
            var dispatcher = new HostEventDispatcher(new Lock(), context.ReplySubscriptions, runtime, logs);
            var adapters = new AdapterManager(Path.Combine(Root, "adapters"), shared, models, context,
                new AdapterEventBridge(dispatcher), runtime, logs);
            try
            {
                foreach (var instance in AdapterPackages.ListInstances().Where(item => item.Enabled))
                    await adapters.LoadInstanceAsync(instance);
                Check(adapters.GetSnapshot().Count == count &&
                      adapters.GetSnapshot().All(item => item is { Loaded: true, Version: "2.0.0" }),
                    "Staged update did not restore enabled instances on fresh startup");
            }
            finally
            {
                await adapters.StopForShutdownAsync();
            }
        }

        public void SeedUserFiles(string component, string id)
        {
            var folder = component == "adapters"
                ? Path.GetDirectoryName(AdapterPackages.Get(id)!.AssemblyPath)!
                : Path.Combine(Root, component, id);
            if (component == "adapters")
            {
                AdapterInstanceStore.Update(AdapterPackages.GetInstance(id)!.ConfigPath, id,
                    item => item.Config["user"] = 42L);
                File.AppendAllText(AdapterPackages.GetInstance(id)!.ConfigPath, "# retain me\n");
            }
            else
            {
                File.WriteAllText(Path.Combine(folder, "config.toml"), "user = 42 # retain me\n");
            }

            Directory.CreateDirectory(Path.Combine(folder, "data"));
            File.WriteAllText(Path.Combine(folder, "data", "user.txt"), "keep-user-data");
        }

        public void AssertUserFiles(string component, string id)
        {
            var folder = component == "adapters"
                ? Path.GetDirectoryName(AdapterPackages.Get(id)!.AssemblyPath)!
                : Path.Combine(Root, component, id);
            if (component == "adapters")
            {
                Check(
                    Convert.ToInt64(
                        AdapterInstanceStore.GetConfig(AdapterPackages.GetInstance(id)!.ConfigPath, id)["user"]) ==
                    42 && File.ReadAllText(AdapterPackages.GetInstance(id)!.ConfigPath).Contains("# retain me"),
                    "Instance config was overwritten");
            }
            else
            {
                var configPath = Path.Combine(folder, "config.toml");
                Check(Convert.ToInt64(ComponentConfigFile.Read(configPath)["user"]) == 42 &&
                      File.ReadAllText(configPath).Contains("# retain me"), "User configuration was overwritten");
            }

            Check(File.ReadAllText(Path.Combine(folder, "data", "user.txt")) == "keep-user-data",
                "User data was overwritten");
        }

        public void AssertPackage(string component, string id)
        {
            var folder = component == "adapters"
                ? Path.GetDirectoryName(AdapterPackages.Get(id)!.AssemblyPath)!
                : Path.Combine(Root, component, id);
            Check(File.ReadAllText(Path.Combine(folder, "payload.txt")) == "version-2", "Payload stayed on v1");
            Check(File.ReadAllText(Path.Combine(folder, "runtimes", "sidecar.txt")) == "v2-sidecar",
                "New sidecar was not installed");
            Check(!File.Exists(Path.Combine(folder, "old-only.txt")), "Removed package file remained installed");
            AssertUserFiles(component, id);
        }
    }
}
