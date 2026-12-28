using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ShiroBot.Adapters;
using ShiroBot.Configuration;
using ShiroBot.Hosting;
using ShiroBot.Hosting.Commands;
using ShiroBot.Hosting.Files;
using ShiroBot.Hosting.Logging;
using ShiroBot.Hosting.Migration;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;
using ShiroBot.SDK.Core;

namespace ShiroBot.Verification;

internal static class DataMigrationVerification
{
    public static async Task RunAsync()
    {
        VerifyExportExclusionsAndSelectiveScopes();
        VerifyPluginModelMetadataReader();
        VerifyArchiveValidationAndSecurity();
        VerifyImportModesAndPreserveApi();
        VerifyStagedPendingImportLifecycle();
        VerifySymlinkRootPreservedOnReplace();
        VerifyConsoleAndCliParsing();
        await VerifyOfflineCliProcessAsync();
        await VerifyHttpEndpointsAsync();
        Console.WriteLine("Data migration export/import, staging, security, CLI and HTTP verification passed.");
    }

    private static void VerifyPluginModelMetadataReader()
    {
        var probe = PluginMetadataReader.TryRead(typeof(DataMigrationVerification).Assembly.Location)
                    ?? throw new Exception("PluginMetadataReader did not read BotPlugin metadata from verification assembly.");
        if (probe.Id != "metadata-models-probe" || !probe.DependencyOnly ||
            probe.Models is null || !probe.Models.SequenceEqual(["QQ", "Telegram"]))
            throw new Exception($"Unexpected Models/DependencyOnly metadata: {probe}");

        var undeclared = PluginMetadataReader.TryRead(typeof(SharedContractPluginProbe.SharedContractPluginProbe).Assembly.Location)
                         ?? throw new Exception("PluginMetadataReader did not read SharedContractPluginProbe.");
        if (undeclared.Models is not null || undeclared.DependencyOnly)
            throw new Exception($"Undeclared plugin unexpectedly reported Models/DependencyOnly: {undeclared}");
    }

    private static void VerifyExportExclusionsAndSelectiveScopes()
    {
        var root = CreateTempRoot("export");
        try
        {
            var paths = CreateSampleHost(root, "source-token", "http://127.0.0.1:7001", showId: true);
            // Add excluded temporary/cache/junk files that must NOT enter the archive.
            WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", ".shirobot", "native", "pkg", "lib.so"), "native");
            WriteFile(Path.Combine(paths.PluginDirectory, ".update", "DemoPlugin", "staged.dll"), "staged");
            WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", ".tmp", "temp.package"), "tmp");
            WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", "old.dll.shirobot-old"), "old");
            WriteFile(Path.Combine(paths.PluginDirectory, ".DS_Store"), "mac");
            WriteFile(Path.Combine(paths.AdapterDirectory, "lagrange", "Thumbs.db"), "win");
            WriteFile(Path.Combine(paths.AdapterDirectory, ".update", "lagrange", "staged.dll"), "staged");

            var archivePath = Path.Combine(root, "backup", "full.zip");
            var exported = DataMigrationService.ExportToFile(paths, archivePath);
            if (!File.Exists(archivePath) || exported.ArchiveBytes <= 0)
                throw new Exception("Export did not create a non-empty zip archive.");

            var partialPath = Path.Combine(root, "backup", "partial.zip");
            const string chosen = "plugins/DemoPlugin/config.toml";
            DataMigrationService.ExportToFile(paths, partialPath, new DataExportOptions(false, Selected: [chosen]));
            using (var portable = ZipFile.Open(partialPath, ZipArchiveMode.Update))
                portable.CreateEntry("ShiroBot.exe");
            var partial = DataMigrationService.InspectArchive(partialPath);
            if (partial.Manifest?.Partial != true || partial.Files.Single().Path != chosen || partial.HasAdapters)
                throw new Exception("Selective export included unexpected files.");
            var staged = DataMigrationService.StageImportFromArchive(paths, archivePath,
                new DataImportOptions(DataImportMode.Merge, Selected: [chosen]));
            if (staged.TotalFiles != 2 || staged.HasAdapters || staged.PluginFiles != 1 ||
                Directory.GetFiles(Path.Combine(paths.PendingImportDirectory, "payload"), "*", SearchOption.AllDirectories).Length != 2)
                throw new Exception("Selective import staged unexpected files.");
            DataMigrationService.DiscardPendingImport(paths);

            using (var zip = ZipFile.OpenRead(archivePath))
            {
                var names = zip.Entries.Select(entry => entry.FullName).ToHashSet(StringComparer.Ordinal);
                foreach (var expected in new[]
                         {
                             "manifest.json",
                             "config.toml",
                             "adapters/lagrange/config.toml",
                             "adapters/lagrange/ShiroBot.LagrangeAdapter.dll",
                             "adapters/lagrange/.shirobot-package-files",
                             "adapters/lagrange/sessions/account1.dat",
                             "plugins/DemoPlugin/DemoPlugin.dll",
                             "plugins/DemoPlugin/config.toml",
                             "plugins/DemoPlugin/data/state.json",
                             "plugins/DisabledPlugin/DisabledPlugin.dll.disable"
                         })
                {
                    if (!names.Contains(expected))
                        throw new Exception($"Expected exported entry missing: {expected}");
                }

                if (names.Any(name => name.Contains(".shirobot/native", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("/.update/", StringComparison.OrdinalIgnoreCase) ||
                                      name.StartsWith("adapters/.update/", StringComparison.OrdinalIgnoreCase) ||
                                      name.StartsWith("plugins/.update/", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("/.tmp/", StringComparison.OrdinalIgnoreCase) ||
                                      name.EndsWith(".shirobot-old", StringComparison.OrdinalIgnoreCase) ||
                                      name.EndsWith(".DS_Store", StringComparison.OrdinalIgnoreCase) ||
                                      name.EndsWith("Thumbs.db", StringComparison.OrdinalIgnoreCase)))
                    throw new Exception("Export included excluded cache, temp, backup or OS metadata files.");
            }

            if (exported.Manifest.Counts.ConfigFiles != 1 ||
                exported.Manifest.Counts.AdapterFiles != 4 ||
                exported.Manifest.Counts.PluginFiles != 4 ||
                exported.Manifest.Counts.TotalFiles != 9)
                throw new Exception($"Unexpected export manifest counts: {exported.Manifest.Counts}");

            var pluginsOnlyPath = Path.Combine(root, "backup", "plugins-only.zip");
            var pluginsOnly = DataMigrationService.ExportToFile(paths, pluginsOnlyPath,
                new DataExportOptions(IncludeConfig: false, IncludeAdapters: false, IncludePlugins: true));
            if (pluginsOnly.Manifest.Includes.Config || pluginsOnly.Manifest.Includes.Adapters ||
                !pluginsOnly.Manifest.Includes.Plugins || pluginsOnly.Manifest.Counts.TotalFiles != 4)
                throw new Exception("Selective export did not respect scope flags.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void VerifyArchiveValidationAndSecurity()
    {
        var root = CreateTempRoot("security");
        try
        {
            // Zip Slip
            var slipZip = CreateCustomZip(Path.Combine(root, "slip.zip"),
                [("../escape.txt", "bad")]);
            AssertThrows<InvalidOperationException>(() => DataMigrationService.InspectArchive(slipZip));

            // Unknown top-level entry
            var unknownZip = CreateCustomZip(Path.Combine(root, "unknown.zip"),
                [("unknown.exe", "binary"), ("config.toml", "showid = false\n")]);
            AssertThrows<InvalidOperationException>(() => DataMigrationService.InspectArchive(unknownZip));

            // Invalid config.toml syntax
            var badTomlZip = CreateCustomZip(Path.Combine(root, "bad-toml.zip"),
                [("config.toml", "[api\nbroken = ")]);
            AssertThrows<InvalidOperationException>(() => DataMigrationService.InspectArchive(badTomlZip));

            // Unsupported manifest version
            var badManifestZip = CreateCustomZip(Path.Combine(root, "bad-manifest.zip"),
                [("manifest.json", """{"format_version":99,"app":"ShiroBot","host_version":"9.0.0"}""")]);
            AssertThrows<InvalidOperationException>(() => DataMigrationService.InspectArchive(badManifestZip));

            // Hand-crafted zip without manifest.json (with macOS __MACOSX noise) is allowed with warning.
            var manualZip = CreateCustomZip(Path.Combine(root, "manual.zip"),
            [
                ("config.toml", "showid = true\n"),
                ("plugins/ManualPlugin/ManualPlugin.dll", "dll"),
                ("__MACOSX/plugins/._ManualPlugin.dll", "junk")
            ]);
            var inspection = DataMigrationService.InspectArchive(manualZip);
            if (inspection.Manifest is not null || !inspection.HasConfig || inspection.HasAdapters ||
                !inspection.HasPlugins || inspection.PluginFiles != 1 || inspection.Warnings.Count == 0)
                throw new Exception("Manual zip without manifest.json was not inspected as expected.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void VerifyImportModesAndPreserveApi()
    {
        var sourceRoot = CreateTempRoot("import-source");
        var targetRoot = CreateTempRoot("import-target");
        try
        {
            var sourcePaths = CreateSampleHost(sourceRoot, "source-secret-token", "http://127.0.0.1:7001", showId: true);
            var archivePath = Path.Combine(sourceRoot, "export.zip");
            DataMigrationService.ExportToFile(sourcePaths, archivePath);

            // Prepare target with its own API config and extra files.
            var targetPaths = CreateSampleHost(targetRoot, "target-docker-token", "http://0.0.0.0:7001", showId: false);
            WriteFile(Path.Combine(targetPaths.AdapterDirectory, "old-adapter", "old.dll"), "old-adapter");
            WriteFile(Path.Combine(targetPaths.PluginDirectory, "ExtraPlugin", "extra.dll"), "extra-plugin");
            WriteFile(Path.Combine(targetPaths.PluginDirectory, ".update", "DemoPlugin", "stale.dll"), "stale");

            // 1. Merge mode + PreserveApiConfig = true
            var mergeResult = DataMigrationService.ApplyImportFromArchive(
                targetPaths, archivePath, new DataImportOptions(DataImportMode.Merge, PreserveApiConfig: true));
            if (mergeResult.Mode != DataImportMode.Merge || !mergeResult.ConfigApplied ||
                !File.Exists(Path.Combine(targetPaths.PluginDirectory, "ExtraPlugin", "extra.dll")) ||
                !File.Exists(Path.Combine(targetPaths.AdapterDirectory, "old-adapter", "old.dll")) ||
                Directory.Exists(Path.Combine(targetPaths.PluginDirectory, ".update")))
                throw new Exception("Merge mode did not preserve extra files or clear stale .update.");

            var mergedConfig = new ConfigManager(targetPaths.ConfigPath).LoadCoreConfig().GetAwaiter().GetResult();
            if (!mergedConfig.Showid || mergedConfig.Api.Token != "target-docker-token" ||
                !mergedConfig.Api.ListenUrls.SequenceEqual(["http://0.0.0.0:7001"]))
                throw new Exception("Merge mode with preserve_api_config did not preserve target [api] while applying other fields.");

            // 2. Replace mode + PreserveApiConfig = false
            var replaceResult = DataMigrationService.ApplyImportFromArchive(
                targetPaths, archivePath, new DataImportOptions(DataImportMode.Replace, PreserveApiConfig: false));
            if (replaceResult.Mode != DataImportMode.Replace ||
                Directory.Exists(Path.Combine(targetPaths.PluginDirectory, "ExtraPlugin")) ||
                Directory.Exists(Path.Combine(targetPaths.AdapterDirectory, "old-adapter")) ||
                !File.Exists(Path.Combine(targetPaths.PluginDirectory, "DemoPlugin", "data", "state.json")))
                throw new Exception("Replace mode did not replace target directories cleanly.");

            var replacedConfig = new ConfigManager(targetPaths.ConfigPath).LoadCoreConfig().GetAwaiter().GetResult();
            if (replacedConfig.Api.Token != "source-secret-token" ||
                !replacedConfig.Api.ListenUrls.SequenceEqual(["http://127.0.0.1:7001"]))
                throw new Exception("Replace mode without preserve_api_config did not import source [api] settings.");
        }
        finally
        {
            Directory.Delete(sourceRoot, true);
            Directory.Delete(targetRoot, true);
        }
    }

    private static void VerifyStagedPendingImportLifecycle()
    {
        var sourceRoot = CreateTempRoot("stage-source");
        var targetRoot = CreateTempRoot("stage-target");
        try
        {
            var sourcePaths = CreateSampleHost(sourceRoot, "staged-token", "http://127.0.0.1:7001", showId: true);
            var archivePath = Path.Combine(sourceRoot, "bundle.zip");
            DataMigrationService.ExportToFile(sourcePaths, archivePath);

            var targetPaths = CreateSampleHost(targetRoot, "original-token", "http://0.0.0.0:7001", showId: false);
            var staged = DataMigrationService.StageImportFromArchive(
                targetPaths, archivePath, new DataImportOptions(DataImportMode.Replace, PreserveApiConfig: true),
                "from-machine-a.zip");
            if (staged.TotalFiles != 9 || staged.SourceFile != "from-machine-a.zip")
                throw new Exception("Staged pending import metadata did not match.");

            if (DataMigrationService.GetPendingImport(targetPaths) is null)
                throw new Exception("GetPendingImport returned null after staging.");

            if (!DataMigrationService.DiscardPendingImport(targetPaths) ||
                DataMigrationService.GetPendingImport(targetPaths) is not null)
                throw new Exception("DiscardPendingImport did not remove pending import.");

            // Stage again and apply as startup would.
            DataMigrationService.StageImportFromArchive(
                targetPaths, archivePath, new DataImportOptions(DataImportMode.Replace, PreserveApiConfig: true),
                "from-machine-a.zip");
            var outcome = DataMigrationService.ApplyPendingImport(targetPaths);
            if (!outcome.Found || !outcome.Applied || outcome.Result is not { TotalFilesApplied: 9 })
                throw new Exception($"ApplyPendingImport failed: {outcome.Error}");
            if (DataMigrationService.GetPendingImport(targetPaths) is not null)
                throw new Exception("ApplyPendingImport did not clean up pending-import directory.");

            var loaded = new ConfigManager(targetPaths.ConfigPath).LoadCoreConfig().GetAwaiter().GetResult();
            if (!loaded.Showid || loaded.Api.Token != "original-token")
                throw new Exception("Pending import startup apply did not apply config and preserve API token.");
        }
        finally
        {
            Directory.Delete(sourceRoot, true);
            Directory.Delete(targetRoot, true);
        }
    }

    private static void VerifySymlinkRootPreservedOnReplace()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = CreateTempRoot("symlink");
        try
        {
            var sourceRoot = Path.Combine(root, "src");
            var sourcePaths = CreateSampleHost(sourceRoot, "tok", "http://127.0.0.1:7001", showId: false);
            var archivePath = Path.Combine(root, "export.zip");
            DataMigrationService.ExportToFile(sourcePaths, archivePath);

            var appRoot = Path.Combine(root, "app");
            var volumeAdapters = Path.Combine(root, "data", "adapters");
            Directory.CreateDirectory(appRoot);
            Directory.CreateDirectory(volumeAdapters);
            WriteFile(Path.Combine(volumeAdapters, "old", "old.txt"), "old");
            var symlinkAdapters = Path.Combine(appRoot, "adapters");
            Directory.CreateSymbolicLink(symlinkAdapters, volumeAdapters);

            var targetPaths = DataMigrationPaths.Resolve(appRoot, Path.Combine(root, "data", "config.toml"),
                symlinkAdapters, Path.Combine(root, "data", "plugins"));
            DataMigrationService.ApplyImportFromArchive(targetPaths, archivePath,
                new DataImportOptions(DataImportMode.Replace, PreserveApiConfig: false));

            if (new DirectoryInfo(symlinkAdapters).LinkTarget is null ||
                Directory.Exists(Path.Combine(volumeAdapters, "old")) ||
                !File.Exists(Path.Combine(volumeAdapters, "lagrange", "config.toml")))
                throw new Exception("Replace mode broke the adapters directory symlink or did not write into its target.");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private static void VerifyConsoleAndCliParsing()
    {
        var tokens = DataMigrationCommand.SplitCommandLine("import \"/tmp/my folder/shirobot backup.zip\" --merge --preserve-api");
        if (!tokens.SequenceEqual(["import", "/tmp/my folder/shirobot backup.zip", "--merge", "--preserve-api"]))
            throw new Exception("Quote-aware console command tokenizer did not preserve spaces in quoted paths.");

        var importArgs = DataMigrationCommand.ParseImportArguments(
            ["/tmp/a.zip", "--merge", "--preserve-api", "--no-restart"],
            allowPathOverrides: false, allowDryRun: false, allowNoRestart: true);
        if (importArgs.ArchivePath != "/tmp/a.zip" || importArgs.Options.Mode != DataImportMode.Merge ||
            !importArgs.Options.PreserveApiConfig || !importArgs.NoRestart)
            throw new Exception("Import argument parser returned unexpected options.");

        AssertThrows<InvalidOperationException>(() =>
            DataMigrationCommand.ParseImportArguments(["/tmp/a.zip", "--merge", "--replace"],
                allowPathOverrides: false, allowDryRun: false, allowNoRestart: true));
    }

    private static async Task VerifyOfflineCliProcessAsync()
    {
        var hostDll = typeof(Program).Assembly.Location;
        if (string.IsNullOrWhiteSpace(hostDll) || !File.Exists(hostDll)) return;

        var sourceRoot = CreateTempRoot("cli-source");
        var targetRoot = CreateTempRoot("cli-target");
        try
        {
            CreateSampleHost(sourceRoot, "cli-src-token", "http://127.0.0.1:7001", showId: true);
            var targetPaths = CreateSampleHost(targetRoot, "cli-dst-token", "http://0.0.0.0:7001", showId: false);
            var exportedZip = Path.Combine(sourceRoot, "out", "migration.zip");

            var exportRun = await RunCliAsync(hostDll, sourceRoot, ["export", exportedZip]);
            if (exportRun.ExitCode != 0 || !File.Exists(exportedZip) || !exportRun.Stdout.Contains("数据导出完成"))
                throw new Exception($"Offline CLI export failed ({exportRun.ExitCode}): {exportRun.Stdout}\n{exportRun.Stderr}");

            var dryRun = await RunCliAsync(hostDll, targetRoot, ["import", exportedZip, "--dry-run"]);
            if (dryRun.ExitCode != 0 || !dryRun.Stdout.Contains("演练模式"))
                throw new Exception($"Offline CLI import --dry-run failed ({dryRun.ExitCode}): {dryRun.Stdout}\n{dryRun.Stderr}");

            // Holding the host directory lock must prevent offline import.
            using (var heldLock = HostDirectoryLock.TryAcquire(targetRoot))
            {
                if (heldLock is null) throw new Exception("Could not acquire test directory lock.");
                var blocked = await RunCliAsync(hostDll, targetRoot, ["import", exportedZip, "--replace"]);
                if (blocked.ExitCode == 0 || !blocked.Stderr.Contains("正在运行"))
                    throw new Exception($"Offline CLI import succeeded while host lock was held: {blocked.Stdout}\n{blocked.Stderr}");
            }

            var importRun = await RunCliAsync(hostDll, targetRoot, ["import", exportedZip, "--merge", "--preserve-api"]);
            if (importRun.ExitCode != 0 || !importRun.Stdout.Contains("数据导入完成"))
                throw new Exception($"Offline CLI import failed ({importRun.ExitCode}): {importRun.Stdout}\n{importRun.Stderr}");

            var importedConfig = await new ConfigManager(targetPaths.ConfigPath).LoadCoreConfig();
            if (!importedConfig.Showid || importedConfig.Api.Token != "cli-dst-token")
                throw new Exception("Offline CLI import --preserve-api did not apply config and preserve API token.");
        }
        finally
        {
            Directory.Delete(sourceRoot, true);
            Directory.Delete(targetRoot, true);
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCliAsync(
        string hostDll,
        string shirobotHome,
        string[] cliArgs)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add(hostDll);
        foreach (var arg in cliArgs) startInfo.ArgumentList.Add(arg);
        startInfo.Environment[HostPaths.RootVariable] = shirobotHome;

        using var process = Process.Start(startInfo) ?? throw new Exception("Failed to start CLI process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static async Task VerifyHttpEndpointsAsync()
    {
        var root = CreateTempRoot("http");
        var paths = CreateSampleHost(root, "http-test-token", "http://127.0.0.1:0", showId: true);
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var origin = $"http://127.0.0.1:{((IPEndPoint)portProbe.LocalEndpoint).Port}";
        portProbe.Stop();

        var configManager = new ConfigManager(paths.ConfigPath);
        var config = await configManager.LoadCoreConfig();
        config.Api.Enable = true;
        config.Api.EnableDashboard = false;
        config.Api.ListenUrls = [origin];
        config.Api.Token = "http-test-token";
        configManager.SaveConfig(paths.ConfigPath, config);

        using var logs = new HostLogHub();
        var settings = new HostConfiguration(root, configManager, config);
        using var files = new TemporaryFileManager(settings.CacheDirectory);
        var power = new HostPowerControl(() => { });
        PluginManager? plugins = null;
        AdapterManager? adapters = null;
        try
        {
            await using var provider = new ServiceCollection()
                .AddShiroBot(settings, power, logs, files)
                .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

            plugins = provider.GetRequiredService<PluginManager>();
            plugins.PluginRootPath = paths.PluginDirectory;
            adapters = provider.GetRequiredService<AdapterManager>();
            var server = provider.GetRequiredService<IHostedService>();
            var consoleCommands = provider.GetRequiredService<DataMigrationConsoleCommands>();
            await server.StartAsync(CancellationToken.None);
            try
            {
                using var client = new HttpClient { BaseAddress = new Uri(origin) };
                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", "http-test-token");

                // 1. Summary
                var summary = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/data/summary");
                if (summary.GetProperty("total_files").GetInt32() != 9 ||
                    summary.GetProperty("pending_import").ValueKind != JsonValueKind.Null)
                    throw new Exception($"Unexpected HTTP summary response: {summary}");

                // 2. Export
                using var exportResponse = await client.GetAsync("/api/v1/system/data/export");
                exportResponse.EnsureSuccessStatusCode();
                if (exportResponse.Content.Headers.ContentType?.MediaType != "application/zip")
                    throw new Exception("Export endpoint did not return application/zip.");
                var archiveBytes = await exportResponse.Content.ReadAsByteArrayAsync();
                if (archiveBytes.Length == 0) throw new Exception("Export endpoint returned empty zip.");

                using var invalidRuntime = await client.GetAsync("/api/v1/system/data/host/invalid");
                if (invalidRuntime.StatusCode != HttpStatusCode.BadRequest)
                    throw new Exception("Migration host endpoint accepted an invalid platform.");

                const string selectedPath = "adapters/lagrange/sessions/account1.dat";
                if (!summary.GetProperty("entries").EnumerateArray().Any(f =>
                        f.GetProperty("path").GetString() == selectedPath && f.GetProperty("bytes").GetInt64() > 0))
                    throw new Exception("Migration summary did not expose the selectable session file.");
                using var filtered = await client.PostAsJsonAsync("/api/v1/system/data/export?config=false", new[] { selectedPath });
                filtered.EnsureSuccessStatusCode();
                using (var zip = new ZipArchive(await filtered.Content.ReadAsStreamAsync(), ZipArchiveMode.Read))
                {
                    if (zip.Entries.Count != 2 || zip.GetEntry(selectedPath) is null)
                        throw new Exception("HTTP selective export returned unexpected entries.");
                }

                // 3. Upload preview (multipart/form-data)
                using var multipart = new MultipartFormDataContent();
                var fileContent = new ByteArrayContent(archiveBytes);
                fileContent.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                multipart.Add(fileContent, "file", "shirobot-export.zip");
                using var uploadResponse = await client.PostAsync("/api/v1/system/data/import/upload", multipart);
                uploadResponse.EnsureSuccessStatusCode();
                var preview = await uploadResponse.Content.ReadFromJsonAsync<JsonElement>();
                var uploadId = preview.GetProperty("upload_id").GetString()!;
                if (preview.GetProperty("contents").GetProperty("total_files").GetInt32() != 9 ||
                    !preview.GetProperty("contents").GetProperty("has_config").GetBoolean())
                    throw new Exception($"Unexpected upload preview response: {preview}");

                // 4. Confirm without restart
                using var confirmResponse = await client.PostAsJsonAsync(
                    $"/api/v1/system/data/import/{uploadId}/confirm",
                    new { mode = "merge", preserve_api_config = true, restart = false, selected = new[] { selectedPath } });
                confirmResponse.EnsureSuccessStatusCode();
                var confirmed = await confirmResponse.Content.ReadFromJsonAsync<JsonElement>();
                if (!confirmed.GetProperty("ok").GetBoolean() ||
                    !confirmed.GetProperty("staged").GetBoolean() ||
                    confirmed.GetProperty("restarting").GetBoolean() ||
                    confirmed.GetProperty("mode").GetString() != "merge")
                    throw new Exception($"Unexpected confirm response: {confirmed}");

                // 5. Summary and restart-notice now reflect pending import
                var summaryWithPending = await client.GetFromJsonAsync<JsonElement>("/api/v1/system/data/summary");
                var notice = await client.GetFromJsonAsync<JsonElement>("/api/v1/restart-notice");
                if (summaryWithPending.GetProperty("pending_import").ValueKind != JsonValueKind.Object ||
                    summaryWithPending.GetProperty("pending_import").GetProperty("total_files").GetInt32() != 2 ||
                    !notice.GetProperty("recommended").GetBoolean())
                    throw new Exception("Pending import was not reflected in summary or restart-notice.");

                // 6. Discard pending import
                using var discardPending = await client.DeleteAsync("/api/v1/system/data/import/pending");
                discardPending.EnsureSuccessStatusCode();
                var noticeAfterDiscard = await client.GetFromJsonAsync<JsonElement>("/api/v1/restart-notice");
                if (noticeAfterDiscard.GetProperty("recommended").GetBoolean())
                    throw new Exception("Discarding pending import did not clear restart notice.");

                // 7. Interactive console commands (export + import --no-restart + status + cancel)
                var consoleZip = Path.Combine(root, "console-export.zip");
                var exportOutcome = consoleCommands.HandleExport([consoleZip]);
                if (!File.Exists(consoleZip) || !exportOutcome.Message.Contains("数据导出完成"))
                    throw new Exception("Console export command failed.");
                var importOutcome = consoleCommands.HandleImport([consoleZip, "--merge", "--preserve-api", "--no-restart"]);
                if (importOutcome.ExitConsoleLoop || !importOutcome.Message.Contains("已暂存"))
                    throw new Exception("Console import --no-restart command failed.");
                if (!consoleCommands.HandleImport(["status"]).Message.Contains("待应用迁移任务"))
                    throw new Exception("Console import status did not show pending task.");
                if (!consoleCommands.HandleImport(["cancel"]).Message.Contains("已取消"))
                    throw new Exception("Console import cancel did not cancel pending task.");
            }
            finally
            {
                await server.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            if (plugins is not null) await plugins.BeginShutdownAsync();
            if (adapters is not null) await adapters.StopForShutdownAsync();
            Directory.Delete(root, true);
        }
    }

    private static DataMigrationPaths CreateSampleHost(string root, string token, string listenUrl, bool showId)
    {
        var paths = DataMigrationPaths.Resolve(root);
        Directory.CreateDirectory(paths.AdapterDirectory);
        Directory.CreateDirectory(paths.PluginDirectory);
        var manager = new ConfigManager(paths.ConfigPath);
        manager.SaveConfig(paths.ConfigPath, new CoreConfig
        {
            Showid = showId,
            Protocols = ["lagrange"],
            Api = new ApiHostConfig
            {
                Enable = true,
                ListenUrls = [listenUrl],
                Token = token
            }
        });

        WriteFile(Path.Combine(paths.AdapterDirectory, "lagrange", "config.toml"), "enabled = true\n");
        WriteFile(Path.Combine(paths.AdapterDirectory, "lagrange", "ShiroBot.LagrangeAdapter.dll"), "adapter-dll");
        WriteFile(Path.Combine(paths.AdapterDirectory, "lagrange", ".shirobot-package-files"),
            "ShiroBot.LagrangeAdapter.dll\n");
        WriteFile(Path.Combine(paths.AdapterDirectory, "lagrange", "sessions", "account1.dat"), "session-bytes");

        WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", "DemoPlugin.dll"), "plugin-dll");
        WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", "config.toml"), "greeting = \"hello\"\n");
        WriteFile(Path.Combine(paths.PluginDirectory, "DemoPlugin", "data", "state.json"), "{\"ok\":true}");
        WriteFile(Path.Combine(paths.PluginDirectory, "DisabledPlugin", "DisabledPlugin.dll.disable"), "disabled-dll");
        return paths;
    }

    private static string CreateCustomZip(string path, (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }

        return path;
    }

    private static void WriteFile(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string CreateTempRoot(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), "ShiroBot.DataMigrationVerification",
            $"{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertThrows<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException)
        {
            return;
        }

        throw new Exception($"Expected {typeof(TException).Name} was not thrown.");
    }
}

[BotPlugin("metadata-models-probe", Models = [BotPlatform.QQ, BotPlatform.Telegram, "qq"], DependencyOnly = true)]
internal sealed class PluginModelMetadataProbe;
