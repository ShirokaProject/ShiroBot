using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShiroBot.Configuration;
using ShiroBot.Update;
using Tomlyn;
using Tomlyn.Parsing;

namespace ShiroBot.Hosting.Migration;

internal enum DataImportMode
{
    Replace,
    Merge
}

internal sealed record DataMigrationPaths(
    string HostRoot,
    string ConfigPath,
    string AdapterDirectory,
    string PluginDirectory)
{
    public string PendingImportDirectory => Path.Combine(HostRoot, "cache", "pending-import");

    public static DataMigrationPaths Resolve(
        string hostRoot,
        string? configPath = null,
        string? adapterDirectory = null,
        string? pluginDirectory = null)
    {
        var root = Path.GetFullPath(hostRoot);
        var resolvedConfig = string.IsNullOrWhiteSpace(configPath)
            ? Path.Combine(root, "config.toml")
            : Path.GetFullPath(configPath);
        var resolvedAdapters = string.IsNullOrWhiteSpace(adapterDirectory)
            ? Path.Combine(root, "adapters")
            : Path.GetFullPath(adapterDirectory);
        var resolvedPlugins = string.IsNullOrWhiteSpace(pluginDirectory)
            ? Path.Combine(root, "plugins")
            : Path.GetFullPath(pluginDirectory);
        return new DataMigrationPaths(root, resolvedConfig, resolvedAdapters, resolvedPlugins);
    }
}

internal sealed record DataExportOptions(
    bool IncludeConfig = true,
    bool IncludeAdapters = true,
    bool IncludePlugins = true,
    HashSet<string>? Selected = null);

internal sealed record DataImportOptions(
    DataImportMode Mode = DataImportMode.Replace,
    bool PreserveApiConfig = false,
    HashSet<string>? Selected = null);

internal sealed record DataMigrationIncludes(
    [property: JsonPropertyName("config")] bool Config,
    [property: JsonPropertyName("adapters")] bool Adapters,
    [property: JsonPropertyName("plugins")] bool Plugins);

internal sealed record DataMigrationCounts(
    [property: JsonPropertyName("config_files")] int ConfigFiles,
    [property: JsonPropertyName("adapter_files")] int AdapterFiles,
    [property: JsonPropertyName("plugin_files")] int PluginFiles,
    [property: JsonPropertyName("total_files")] int TotalFiles,
    [property: JsonPropertyName("total_bytes")] long TotalBytes);

internal sealed record DataMigrationManifest(
    [property: JsonPropertyName("format_version")] int FormatVersion,
    [property: JsonPropertyName("app")] string App,
    [property: JsonPropertyName("host_version")] string HostVersion,
    [property: JsonPropertyName("exported_at")] DateTimeOffset ExportedAt,
    [property: JsonPropertyName("includes")] DataMigrationIncludes Includes,
    [property: JsonPropertyName("counts")] DataMigrationCounts Counts,
    [property: JsonPropertyName("partial")] bool Partial = false);

internal sealed record MigrationFile(string Path, long Bytes);

internal sealed record DataExportResult(
    string ArchivePath,
    DataMigrationManifest Manifest,
    long ArchiveBytes);

internal sealed record DataImportInspection(
    DataMigrationManifest? Manifest,
    bool HasConfig,
    bool HasAdapters,
    bool HasPlugins,
    int ConfigFiles,
    int AdapterFiles,
    int PluginFiles,
    int TotalFiles,
    long TotalBytes,
    IReadOnlyList<string> Adapters,
    IReadOnlyList<string> Plugins,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<MigrationFile> Files);

internal sealed record PendingImportInfo(
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("preserve_api_config")] bool PreserveApiConfig,
    [property: JsonPropertyName("staged_at")] DateTimeOffset StagedAt,
    [property: JsonPropertyName("source_file")] string? SourceFile,
    [property: JsonPropertyName("has_config")] bool HasConfig,
    [property: JsonPropertyName("has_adapters")] bool HasAdapters,
    [property: JsonPropertyName("has_plugins")] bool HasPlugins,
    [property: JsonPropertyName("config_files")] int ConfigFiles,
    [property: JsonPropertyName("adapter_files")] int AdapterFiles,
    [property: JsonPropertyName("plugin_files")] int PluginFiles,
    [property: JsonPropertyName("total_files")] int TotalFiles,
    [property: JsonPropertyName("total_bytes")] long TotalBytes,
    [property: JsonPropertyName("adapters")] IReadOnlyList<string> Adapters,
    [property: JsonPropertyName("plugins")] IReadOnlyList<string> Plugins);

internal sealed record DataMigrationSummary(
    bool HasConfig,
    long ConfigBytes,
    int AdapterFiles,
    long AdapterBytes,
    IReadOnlyList<string> Adapters,
    int PluginFiles,
    long PluginBytes,
    IReadOnlyList<string> Plugins,
    int TotalFiles,
    long TotalBytes,
    PendingImportInfo? PendingImport,
    IReadOnlyList<MigrationFile> Files);

internal sealed record DataImportApplyResult(
    DataImportMode Mode,
    bool PreserveApiConfig,
    bool ConfigApplied,
    int AdapterFilesApplied,
    int PluginFilesApplied,
    int TotalFilesApplied);

internal sealed record PendingImportApplyOutcome(
    bool Found,
    bool Applied,
    DataImportApplyResult? Result,
    string? Error,
    string? QuarantinedPath);

/// <summary>
///     Exports, validates, stages and transactionally applies ShiroBot runtime data
///     (<c>config.toml</c>, <c>adapters/</c>, <c>plugins/</c>).
/// </summary>
internal static class DataMigrationService
{
    public const int CurrentFormatVersion = 1;
    public const string ManifestEntryName = "manifest.json";
    public const string ConfigEntryName = "config.toml";
    public const string AdaptersPrefix = "adapters/";
    public const string PluginsPrefix = "plugins/";

    public const long MaxArchiveBytes = 512L * 1024L * 1024L;
    public const long MaxExtractedBytes = 2L * 1024L * 1024L * 1024L;
    public const int MaxArchiveEntries = 50_000;

    private const string PendingMetadataFileName = "pending.json";
    private const string PayloadDirectoryName = "payload";
    private const string BackupSuffix = ".shirobot-old";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly TomlSerializerOptions CoreConfigTomlOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        MaxDepth = 64
    };

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".DS_Store",
        "Thumbs.db",
        "desktop.ini"
    };

    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".update",
        ".tmp"
    };

    public static string CreateDefaultArchiveFileName(DateTimeOffset? now = null) =>
        $"shirobot-backup-{(now ?? DateTimeOffset.Now):yyyyMMdd-HHmmss}.zip";

    public static bool TryParseImportMode(string? value, out DataImportMode mode)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals("replace", StringComparison.OrdinalIgnoreCase))
        {
            mode = DataImportMode.Replace;
            return true;
        }

        if (value.Equals("merge", StringComparison.OrdinalIgnoreCase))
        {
            mode = DataImportMode.Merge;
            return true;
        }

        mode = DataImportMode.Replace;
        return false;
    }

    public static string FormatMode(DataImportMode mode) => mode == DataImportMode.Merge ? "merge" : "replace";

    public static DataMigrationSummary GetSummary(DataMigrationPaths paths)
    {
        var hasConfig = File.Exists(paths.ConfigPath);
        var configBytes = hasConfig ? new FileInfo(paths.ConfigPath).Length : 0L;

        var adapterEntries = CollectDirectoryFiles(paths.AdapterDirectory, null);
        var pluginEntries = CollectDirectoryFiles(paths.PluginDirectory, null);

        var adapterBytes = adapterEntries.Sum(entry => entry.Length);
        var pluginBytes = pluginEntries.Sum(entry => entry.Length);
        var totalFiles = (hasConfig ? 1 : 0) + adapterEntries.Count + pluginEntries.Count;
        var totalBytes = configBytes + adapterBytes + pluginBytes;

        return new DataMigrationSummary(
            hasConfig,
            configBytes,
            adapterEntries.Count,
            adapterBytes,
            ExtractTopLevelNames(adapterEntries.Select(entry => entry.RelativePath)),
            pluginEntries.Count,
            pluginBytes,
            ExtractTopLevelNames(pluginEntries.Select(entry => entry.RelativePath)),
            totalFiles,
            totalBytes,
            GetPendingImport(paths),
            adapterEntries.Select(f => new MigrationFile(AdaptersPrefix + f.RelativePath, f.Length))
                .Concat(pluginEntries.Select(f => new MigrationFile(PluginsPrefix + f.RelativePath, f.Length))).ToList());
    }

    public static PendingImportInfo? GetPendingImport(DataMigrationPaths paths)
    {
        var metadataPath = Path.Combine(paths.PendingImportDirectory, PendingMetadataFileName);
        if (!File.Exists(metadataPath)) return null;
        try
        {
            return JsonSerializer.Deserialize<PendingImportInfo>(File.ReadAllText(metadataPath), JsonOptions);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static bool DiscardPendingImport(DataMigrationPaths paths)
    {
        if (!Directory.Exists(paths.PendingImportDirectory)) return false;
        Directory.Delete(paths.PendingImportDirectory, true);
        return true;
    }

    public static DataExportResult ExportToFile(
        DataMigrationPaths paths,
        string outputPath,
        DataExportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new DataExportOptions();
        if (!options.IncludeConfig && !options.IncludeAdapters && !options.IncludePlugins)
            throw new InvalidOperationException("至少需要选择一项要导出的数据（config、adapters 或 plugins）。");

        var finalPath = Path.GetFullPath(outputPath);
        var parentDirectory = Path.GetDirectoryName(finalPath)
                              ?? throw new InvalidOperationException("导出路径无效。");
        Directory.CreateDirectory(parentDirectory);

        var tempPath = Path.Combine(parentDirectory, $".shirobot-export-{Guid.NewGuid():N}.tmp");
        var excludedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { finalPath, tempPath };

        try
        {
            var includeConfig = options.IncludeConfig && File.Exists(paths.ConfigPath);
            var adapterEntries = options.IncludeAdapters
                ? CollectDirectoryFiles(paths.AdapterDirectory, excludedPaths)
                : [];
            var pluginEntries = options.IncludePlugins
                ? CollectDirectoryFiles(paths.PluginDirectory, excludedPaths)
                : [];

            if (options.Selected is { } selected)
            {
                adapterEntries.RemoveAll(f => !selected.Contains(AdaptersPrefix + f.RelativePath));
                pluginEntries.RemoveAll(f => !selected.Contains(PluginsPrefix + f.RelativePath));
                if (adapterEntries.Count + pluginEntries.Count != selected.Count)
                    throw new InvalidOperationException("所选文件已变化，请刷新后重新选择。");
                if (!includeConfig && selected.Count == 0)
                    throw new InvalidOperationException("请至少选择一个文件。");
            }

            var configFiles = 0;
            long totalBytes = 0;

            DataMigrationManifest manifest;
            using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                if (includeConfig)
                {
                    byte[] configBytes;
                    using (ConfigFileLock.Acquire(paths.ConfigPath))
                    {
                        configBytes = ReadAllBytesShared(paths.ConfigPath);
                    }

                    var entry = archive.CreateEntry(ConfigEntryName, CompressionLevel.Fastest);
                    entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTimeUtc(paths.ConfigPath), TimeSpan.Zero);
                    using (var entryStream = entry.Open())
                    {
                        entryStream.Write(configBytes, 0, configBytes.Length);
                    }

                    configFiles = 1;
                    totalBytes += configBytes.Length;
                }

                foreach (var file in adapterEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalBytes += AddFileEntry(archive, AdaptersPrefix + file.RelativePath, file.FullPath);
                }

                foreach (var file in pluginEntries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalBytes += AddFileEntry(archive, PluginsPrefix + file.RelativePath, file.FullPath);
                }

                manifest = new DataMigrationManifest(
                    CurrentFormatVersion,
                    "ShiroBot",
                    HostSelfUpdater.CurrentVersion,
                    DateTimeOffset.UtcNow,
                    new DataMigrationIncludes(
                        options.IncludeConfig && includeConfig,
                        options.IncludeAdapters && (options.Selected is null || adapterEntries.Count > 0),
                        options.IncludePlugins && (options.Selected is null || pluginEntries.Count > 0)),
                    new DataMigrationCounts(
                        configFiles,
                        adapterEntries.Count,
                        pluginEntries.Count,
                        configFiles + adapterEntries.Count + pluginEntries.Count,
                        totalBytes),
                    options.Selected is not null);

                var manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Fastest);
                using (var manifestStream = manifestEntry.Open())
                {
                    JsonSerializer.Serialize(manifestStream, manifest, JsonOptions);
                }
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return new DataExportResult(finalPath, manifest, new FileInfo(finalPath).Length);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static DataImportInspection InspectArchive(string archivePath)
    {
        var fullPath = Path.GetFullPath(archivePath);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("迁移压缩包不存在。", fullPath);
        var info = new FileInfo(fullPath);
        if (info.Length == 0) throw new InvalidOperationException("迁移压缩包为空。");
        if (info.Length > MaxArchiveBytes)
            throw new InvalidOperationException($"迁移压缩包不能超过 {MaxArchiveBytes / (1024 * 1024)} MiB。");

        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(fullPath);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("迁移文件不是有效的 ZIP 压缩包。", ex);
        }

        using (archive)
        {
            return InspectOpenArchive(archive);
        }
    }

    private static DataImportInspection FilterImport(DataImportInspection source, DataImportOptions options)
    {
        if ((options.Selected is not null || source.Manifest?.Partial == true) && options.Mode != DataImportMode.Merge)
            throw new InvalidOperationException("部分文件迁入仅支持合并模式，以保留其他本机文件。");
        if (options.Selected is not { } selected) return source;
        var files = source.Files.Where(f => selected.Contains(f.Path)).ToList();
        if (files.Count != selected.Count || (!source.HasConfig && files.Count == 0))
            throw new InvalidOperationException("请选择迁移包中有效的文件。");
        var adapters = files.Where(f => f.Path.StartsWith(AdaptersPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path[AdaptersPrefix.Length..]).ToList();
        var plugins = files.Where(f => f.Path.StartsWith(PluginsPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.Path[PluginsPrefix.Length..]).ToList();
        return source with
        {
            Files = files, HasAdapters = adapters.Count > 0, HasPlugins = plugins.Count > 0,
            AdapterFiles = adapters.Count, PluginFiles = plugins.Count,
            Adapters = ExtractTopLevelNames(adapters), Plugins = ExtractTopLevelNames(plugins),
            TotalFiles = files.Count + source.ConfigFiles,
            TotalBytes = source.TotalBytes - source.Files.Sum(f => f.Bytes) + files.Sum(f => f.Bytes)
        };
    }

    public static PendingImportInfo StageImportFromArchive(
        DataMigrationPaths paths,
        string archivePath,
        DataImportOptions options,
        string? sourceFileName = null,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(archivePath);
        var inspection = FilterImport(InspectArchive(fullPath), options);

        var cacheRoot = Path.GetDirectoryName(paths.PendingImportDirectory)!;
        Directory.CreateDirectory(cacheRoot);

        var stagingDirectory = Path.Combine(cacheRoot, $"pending-import.staging-{Guid.NewGuid():N}");
        var payloadDirectory = Path.Combine(stagingDirectory, PayloadDirectoryName);
        Directory.CreateDirectory(payloadDirectory);

        try
        {
            ExtractValidatedArchive(fullPath, payloadDirectory, options.Selected, cancellationToken);

            var metadata = new PendingImportInfo(
                FormatMode(options.Mode),
                options.PreserveApiConfig,
                DateTimeOffset.UtcNow,
                string.IsNullOrWhiteSpace(sourceFileName) ? Path.GetFileName(fullPath) : Path.GetFileName(sourceFileName),
                inspection.HasConfig,
                inspection.HasAdapters,
                inspection.HasPlugins,
                inspection.ConfigFiles,
                inspection.AdapterFiles,
                inspection.PluginFiles,
                inspection.TotalFiles,
                inspection.TotalBytes,
                inspection.Adapters,
                inspection.Plugins);

            var metadataPath = Path.Combine(stagingDirectory, PendingMetadataFileName);
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata, JsonOptions));

            SwapDirectory(stagingDirectory, paths.PendingImportDirectory);
            return metadata;
        }
        catch
        {
            TryDeleteDirectory(stagingDirectory);
            throw;
        }
    }

    public static DataImportApplyResult ApplyImportFromArchive(
        DataMigrationPaths paths,
        string archivePath,
        DataImportOptions options,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(archivePath);
        var inspection = FilterImport(InspectArchive(fullPath), options);

        var tempDirectory = Path.Combine(Path.GetTempPath(), "ShiroBot", "data_import_apply", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        try
        {
            ExtractValidatedArchive(fullPath, tempDirectory, options.Selected, cancellationToken);
            return ApplyPayload(paths, tempDirectory, options, inspection.HasConfig, inspection.HasAdapters,
                inspection.HasPlugins);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    public static PendingImportApplyOutcome ApplyPendingImport(DataMigrationPaths paths)
    {
        var pendingDirectory = paths.PendingImportDirectory;
        var metadataPath = Path.Combine(pendingDirectory, PendingMetadataFileName);
        if (!File.Exists(metadataPath))
            return new PendingImportApplyOutcome(false, false, null, null, null);

        try
        {
            var metadata = JsonSerializer.Deserialize<PendingImportInfo>(File.ReadAllText(metadataPath), JsonOptions)
                           ?? throw new InvalidOperationException("暂存导入元数据无效。");
            if (!TryParseImportMode(metadata.Mode, out var mode))
                throw new InvalidOperationException($"不支持的导入模式: {metadata.Mode}");

            var payloadDirectory = Path.Combine(pendingDirectory, PayloadDirectoryName);
            if (!Directory.Exists(payloadDirectory))
                throw new InvalidOperationException("暂存导入数据目录缺失。");

            var options = new DataImportOptions(mode, metadata.PreserveApiConfig);
            var result = ApplyPayload(paths, payloadDirectory, options, metadata.HasConfig, metadata.HasAdapters,
                metadata.HasPlugins);

            TryDeleteDirectory(pendingDirectory);
            return new PendingImportApplyOutcome(true, true, result, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or JsonException or ArgumentException)
        {
            var quarantined = QuarantineFailedPending(pendingDirectory);
            return new PendingImportApplyOutcome(true, false, null, ex.Message, quarantined);
        }
    }

    private static DataImportInspection InspectOpenArchive(ZipArchive archive)
    {
        var files = new List<MigrationFile>();
        if (archive.Entries.Count > MaxArchiveEntries)
            throw new InvalidOperationException($"迁移压缩包内文件数量超过上限（最多 {MaxArchiveEntries} 项）。");

        DataMigrationManifest? manifest = null;
        var hasConfig = false;
        var hasAdaptersEntry = false;
        var hasPluginsEntry = false;
        var configFiles = 0;
        var adapterFiles = 0;
        var pluginFiles = 0;
        long totalBytes = 0;
        var adapterPaths = new List<string>();
        var pluginPaths = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in archive.Entries)
        {
            var normalized = NormalizeArchiveEntryPath(entry.FullName);
            if (IsIgnoredArchiveEntry(normalized)) continue;

            if (IsZipSymlink(entry))
                throw new InvalidOperationException($"迁移压缩包不允许包含符号链接: {entry.FullName}");

            ValidateArchiveEntryPath(normalized);
            // Portable exports also contain a launcher. Never install it through data import.
            if (normalized is "ShiroBot" or "ShiroBot.exe") continue;

            if (entry.Length < 0 || entry.Length > MaxExtractedBytes - totalBytes)
                throw new InvalidOperationException("迁移压缩包解压后体积超过上限（2 GiB）。");

            var isDirectory = normalized.EndsWith('/');
            if (isDirectory)
            {
                if (normalized.Equals(AdaptersPrefix, StringComparison.OrdinalIgnoreCase) ||
                    normalized.StartsWith(AdaptersPrefix, StringComparison.OrdinalIgnoreCase))
                    hasAdaptersEntry = true;
                else if (normalized.Equals(PluginsPrefix, StringComparison.OrdinalIgnoreCase) ||
                         normalized.StartsWith(PluginsPrefix, StringComparison.OrdinalIgnoreCase))
                    hasPluginsEntry = true;
                else
                    throw new InvalidOperationException($"迁移压缩包包含不支持的目录: {entry.FullName}");
                continue;
            }

            if (!seenFiles.Add(normalized))
                throw new InvalidOperationException($"迁移压缩包包含重复的文件路径: {normalized}");

            if (normalized.Equals(ManifestEntryName, StringComparison.OrdinalIgnoreCase))
            {
                manifest = ReadManifest(entry);
                continue;
            }

            if (normalized.Equals(ConfigEntryName, StringComparison.OrdinalIgnoreCase))
            {
                ValidateCoreConfigEntry(entry);
                hasConfig = true;
                configFiles = 1;
                totalBytes += entry.Length;
                continue;
            }

            if (normalized.StartsWith(AdaptersPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var relative = normalized[AdaptersPrefix.Length..];
                if (IsExcludedRelativePath(relative)) continue;
                hasAdaptersEntry = true;
                adapterFiles++;
                totalBytes += entry.Length;
                adapterPaths.Add(relative);
                files.Add(new MigrationFile(normalized, entry.Length));
                continue;
            }

            if (normalized.StartsWith(PluginsPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var relative = normalized[PluginsPrefix.Length..];
                if (IsExcludedRelativePath(relative)) continue;
                hasPluginsEntry = true;
                pluginFiles++;
                totalBytes += entry.Length;
                pluginPaths.Add(relative);
                files.Add(new MigrationFile(normalized, entry.Length));
                continue;
            }

            throw new InvalidOperationException($"迁移压缩包包含不受支持的文件: {entry.FullName}（仅允许 config.toml、adapters/、plugins/ 与 manifest.json）。");
        }

        var hasAdapters = hasAdaptersEntry || manifest?.Includes.Adapters == true;
        var hasPlugins = hasPluginsEntry || manifest?.Includes.Plugins == true;

        if (!hasConfig && !hasAdapters && !hasPlugins)
            throw new InvalidOperationException("迁移压缩包不包含任何可导入数据（未找到 config.toml、adapters/ 或 plugins/）。");

        var warnings = new List<string>();
        if (manifest is null)
            warnings.Add("压缩包中未包含 manifest.json，将按目录结构（config.toml / adapters / plugins）直接导入。");
        else if (!string.IsNullOrWhiteSpace(manifest.HostVersion) &&
                 !string.Equals(manifest.HostVersion, HostSelfUpdater.CurrentVersion, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"备份由 ShiroBot {manifest.HostVersion} 导出，当前宿主版本为 {HostSelfUpdater.CurrentVersion}。");

        return new DataImportInspection(
            manifest,
            hasConfig,
            hasAdapters,
            hasPlugins,
            configFiles,
            adapterFiles,
            pluginFiles,
            configFiles + adapterFiles + pluginFiles,
            totalBytes,
            ExtractTopLevelNames(adapterPaths),
            ExtractTopLevelNames(pluginPaths),
            warnings, files);
    }

    private static void ExtractValidatedArchive(
        string archivePath,
        string destinationRoot,
        HashSet<string>? selected,
        CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(destinationRoot);
        using var archive = ZipFile.OpenRead(archivePath);
        long extractedBytes = 0;

        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalized = NormalizeArchiveEntryPath(entry.FullName);
            if (IsIgnoredArchiveEntry(normalized)) continue;
            if (IsZipSymlink(entry))
                throw new InvalidOperationException($"迁移压缩包不允许包含符号链接: {entry.FullName}");

            ValidateArchiveEntryPath(normalized);
            // Portable exports also contain a launcher. Never install it through data import.
            if (normalized is "ShiroBot" or "ShiroBot.exe") continue;
            if (normalized.EndsWith('/')) continue;
            if (normalized.Equals(ManifestEntryName, StringComparison.OrdinalIgnoreCase)) continue;

            if (normalized.StartsWith(AdaptersPrefix, StringComparison.OrdinalIgnoreCase) &&
                IsExcludedRelativePath(normalized[AdaptersPrefix.Length..]))
                continue;
            if (normalized.StartsWith(PluginsPrefix, StringComparison.OrdinalIgnoreCase) &&
                IsExcludedRelativePath(normalized[PluginsPrefix.Length..]))
                continue;

            if (selected is not null && !normalized.Equals(ConfigEntryName, StringComparison.OrdinalIgnoreCase)
                && !selected.Contains(normalized)) continue;

            var destination = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!IsUnder(root, destination))
                throw new InvalidOperationException($"迁移压缩包包含越界路径: {entry.FullName}");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            using var source = entry.Open();
            using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                extractedBytes += read;
                if (extractedBytes > MaxExtractedBytes)
                    throw new InvalidOperationException("迁移压缩包实际解压体积超过上限（2 GiB）。");
                target.Write(buffer, 0, read);
            }
        }
    }

    private static DataImportApplyResult ApplyPayload(
        DataMigrationPaths paths,
        string payloadRoot,
        DataImportOptions options,
        bool hasConfig,
        bool hasAdapters,
        bool hasPlugins)
    {
        var rollbackActions = new Stack<Action>();
        var commitActions = new List<Action>();

        try
        {
            var configApplied = false;
            if (hasConfig)
            {
                var sourceConfig = Path.Combine(payloadRoot, ConfigEntryName);
                if (File.Exists(sourceConfig))
                {
                    ApplyConfigFile(sourceConfig, paths.ConfigPath, options.PreserveApiConfig, rollbackActions, commitActions);
                    configApplied = true;
                }
            }

            var adapterFilesApplied = 0;
            if (hasAdapters)
            {
                var sourceAdapters = Path.Combine(payloadRoot, "adapters");
                adapterFilesApplied = ApplyDirectory(sourceAdapters, paths.AdapterDirectory, options.Mode,
                    rollbackActions, commitActions);
            }

            var pluginFilesApplied = 0;
            if (hasPlugins)
            {
                var sourcePlugins = Path.Combine(payloadRoot, "plugins");
                pluginFilesApplied = ApplyDirectory(sourcePlugins, paths.PluginDirectory, options.Mode,
                    rollbackActions, commitActions);
            }

            foreach (var commit in commitActions)
            {
                try
                {
                    commit();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            return new DataImportApplyResult(
                options.Mode,
                options.PreserveApiConfig,
                configApplied,
                adapterFilesApplied,
                pluginFilesApplied,
                (configApplied ? 1 : 0) + adapterFilesApplied + pluginFilesApplied);
        }
        catch
        {
            while (rollbackActions.Count > 0)
            {
                var rollback = rollbackActions.Pop();
                try
                {
                    rollback();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            throw;
        }
    }

    private static void ApplyConfigFile(
        string sourceConfigPath,
        string targetConfigPath,
        bool preserveApiConfig,
        Stack<Action> rollbackActions,
        List<Action> commitActions)
    {
        var importedText = File.ReadAllText(sourceConfigPath);
        ValidateCoreConfigText(importedText);

        var targetFull = Path.GetFullPath(targetConfigPath);
        var targetParent = Path.GetDirectoryName(targetFull)!;
        Directory.CreateDirectory(targetParent);

        using var fileLock = ConfigFileLock.Acquire(targetFull);

        if (preserveApiConfig && File.Exists(targetFull))
        {
            var existingMap = ComponentConfigFile.Read(targetFull);
            if (existingMap.TryGetValue("api", out var existingApi) && existingApi is not null)
            {
                importedText = TomlDocumentEditor.Apply(importedText,
                    [new TomlChange("api", existingApi, TomlChangeKind.Replace)]);
                ValidateCoreConfigText(importedText);
            }
        }

        var token = Guid.NewGuid().ToString("N");
        var tempTarget = targetFull + $".import-tmp-{token}";
        var backupTarget = targetFull + $".import-bak-{token}";
        File.WriteAllText(tempTarget, importedText);

        var hadOriginal = File.Exists(targetFull);
        if (hadOriginal)
        {
            File.Move(targetFull, backupTarget, overwrite: true);
            rollbackActions.Push(() =>
            {
                TryDeleteFile(targetFull);
                if (File.Exists(backupTarget)) File.Move(backupTarget, targetFull, overwrite: true);
            });
            commitActions.Add(() => TryDeleteFile(backupTarget));
        }
        else
        {
            rollbackActions.Push(() => TryDeleteFile(targetFull));
        }

        try
        {
            File.Move(tempTarget, targetFull, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempTarget);
            throw;
        }
    }

    private static int ApplyDirectory(
        string sourceDirectory,
        string targetDirectory,
        DataImportMode mode,
        Stack<Action> rollbackActions,
        List<Action> commitActions)
    {
        var targetFull = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(targetFull);

        var backupRoot = Path.Combine(targetFull, ".tmp", $"import-backup-{Guid.NewGuid():N}");
        var backupCreated = false;

        string EnsureBackupRoot()
        {
            if (!backupCreated)
            {
                Directory.CreateDirectory(backupRoot);
                backupCreated = true;
                commitActions.Add(() =>
                {
                    TryDeleteDirectory(backupRoot);
                    StartupTempCleanup.DeleteEmpty(Path.Combine(targetFull, ".tmp"));
                });
            }

            return backupRoot;
        }

        if (mode == DataImportMode.Replace)
        {
            // Keep targetFull itself intact (e.g. Docker /app/adapters -> /data/adapters symlink) and move its children aside.
            var movedEntries = new List<(string Original, string Backup, bool IsDirectory)>();
            foreach (var entry in Directory.EnumerateFileSystemEntries(targetFull))
            {
                var name = Path.GetFileName(entry);
                if (name.Equals(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var isDir = Directory.Exists(entry);
                var backupDestination = Path.Combine(EnsureBackupRoot(), name);
                if (isDir) Directory.Move(entry, backupDestination);
                else File.Move(entry, backupDestination);
                movedEntries.Add((entry, backupDestination, isDir));
            }

            if (movedEntries.Count > 0)
            {
                rollbackActions.Push(() =>
                {
                    foreach (var (original, backup, isDir) in movedEntries)
                    {
                        if (isDir)
                        {
                            TryDeleteDirectory(original);
                            if (Directory.Exists(backup)) Directory.Move(backup, original);
                        }
                        else
                        {
                            TryDeleteFile(original);
                            if (File.Exists(backup)) File.Move(backup, original, overwrite: true);
                        }
                    }

                    TryDeleteDirectory(backupRoot);
                    StartupTempCleanup.DeleteEmpty(Path.Combine(targetFull, ".tmp"));
                });
            }
        }
        else
        {
            // In merge mode, discard any stale .update staging folder so old queued updates cannot overwrite imported files.
            var staleUpdate = Path.Combine(targetFull, ".update");
            if (Directory.Exists(staleUpdate))
            {
                var backupUpdate = Path.Combine(EnsureBackupRoot(), ".update");
                Directory.Move(staleUpdate, backupUpdate);
                rollbackActions.Push(() =>
                {
                    TryDeleteDirectory(staleUpdate);
                    if (Directory.Exists(backupUpdate)) Directory.Move(backupUpdate, staleUpdate);
                });
            }
        }

        if (!Directory.Exists(sourceDirectory)) return 0;

        var files = Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();

        var createdFiles = new List<string>();
        var replacedFiles = new List<(string Original, string Backup)>();

        rollbackActions.Push(() =>
        {
            foreach (var created in createdFiles) TryDeleteFile(created);
            foreach (var (original, backup) in replacedFiles)
            {
                TryDeleteFile(original);
                if (File.Exists(backup)) File.Move(backup, original, overwrite: true);
            }

            if (mode == DataImportMode.Replace)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(targetFull))
                {
                    if (Path.GetFileName(entry).Equals(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(entry)) TryDeleteDirectory(entry);
                    else TryDeleteFile(entry);
                }
            }
        });

        foreach (var sourceFile in files)
        {
            var relative = Path.GetRelativePath(sourceDirectory, sourceFile);
            var destination = Path.GetFullPath(Path.Combine(targetFull, relative));
            if (!IsUnder(targetFull, destination))
                throw new InvalidOperationException($"导入路径越界: {relative}");

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            if (File.Exists(destination))
            {
                var backupDestination = Path.Combine(EnsureBackupRoot(), "replaced", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backupDestination)!);
                File.Move(destination, backupDestination, overwrite: true);
                replacedFiles.Add((destination, backupDestination));
            }
            else
            {
                createdFiles.Add(destination);
            }

            File.Copy(sourceFile, destination, overwrite: false);
        }

        return files.Length;
    }

    private static DataMigrationManifest ReadManifest(ZipArchiveEntry entry)
    {
        if (entry.Length > 1024 * 1024)
            throw new InvalidOperationException("manifest.json 文件过大。");

        using var stream = entry.Open();
        DataMigrationManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<DataMigrationManifest>(stream, JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("manifest.json 不是有效的 JSON。", ex);
        }

        if (manifest is null)
            throw new InvalidOperationException("manifest.json 内容为空。");
        if (!string.Equals(manifest.App, "ShiroBot", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"manifest.json 标识的应用不受支持: {manifest.App}");
        if (manifest.FormatVersion != CurrentFormatVersion)
            throw new InvalidOperationException($"不支持的迁移包格式版本: v{manifest.FormatVersion}（当前仅支持 v{CurrentFormatVersion}）。");

        return manifest;
    }

    private static void ValidateCoreConfigEntry(ZipArchiveEntry entry)
    {
        if (entry.Length > 16L * 1024 * 1024)
            throw new InvalidOperationException("config.toml 文件过大。");

        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var text = reader.ReadToEnd();
        ValidateCoreConfigText(text);
    }

    private static void ValidateCoreConfigText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("config.toml 内容不能为空。");

        try
        {
            SyntaxParser.ParseStrict(text);
            var loaded = TomlSerializer.Deserialize<CoreConfig>(text, CoreConfigTomlOptions)
                         ?? throw new InvalidOperationException("config.toml 反序列化结果为空。");
            loaded.Logs.Validate();
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException("config.toml 格式无效: " + ex.Message, ex);
        }
    }

    private static List<CollectedFile> CollectDirectoryFiles(string rootDirectory, HashSet<string>? excludedFullPaths)
    {
        var results = new List<CollectedFile>();
        if (!Directory.Exists(rootDirectory)) return results;

        var fullRoot = Path.GetFullPath(rootDirectory);
        CollectRecursive(fullRoot, fullRoot, results, excludedFullPaths);
        results.Sort((left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));
        return results;
    }

    private static void CollectRecursive(
        string root,
        string current,
        List<CollectedFile> results,
        HashSet<string>? excludedFullPaths)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(current))
        {
            var fullEntry = Path.GetFullPath(entry);
            if (excludedFullPaths is not null && excludedFullPaths.Contains(fullEntry)) continue;

            var attributes = File.GetAttributes(fullEntry);
            // Never follow symlinks inside adapters/ or plugins/.
            if ((attributes & FileAttributes.ReparsePoint) != 0) continue;

            var relative = Path.GetRelativePath(root, fullEntry).Replace('\\', '/');
            if (IsExcludedRelativePath(relative)) continue;

            if ((attributes & FileAttributes.Directory) != 0)
            {
                CollectRecursive(root, fullEntry, results, excludedFullPaths);
            }
            else
            {
                var length = new FileInfo(fullEntry).Length;
                results.Add(new CollectedFile(fullEntry, relative, length));
            }
        }
    }

    private static long AddFileEntry(ZipArchive archive, string entryName, string sourcePath)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
        entry.LastWriteTime = new DateTimeOffset(File.GetLastWriteTimeUtc(sourcePath), TimeSpan.Zero);

        long written = 0;
        using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var target = entry.Open();
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            target.Write(buffer, 0, read);
            written += read;
        }

        return written;
    }

    private static byte[] ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static bool IsExcludedRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').Trim('/');
        if (normalized.Length == 0) return true;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            if (ExcludedDirectoryNames.Contains(segment)) return true;
            if (segment.Equals(".shirobot", StringComparison.OrdinalIgnoreCase) &&
                i + 1 < segments.Length &&
                segments[i + 1].Equals("native", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        var fileName = segments[^1];
        return IgnoredFileNames.Contains(fileName) ||
               fileName.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeArchiveEntryPath(string fullName) =>
        fullName.Replace('\\', '/');

    private static bool IsIgnoredArchiveEntry(string normalized)
    {
        if (string.IsNullOrWhiteSpace(normalized)) return true;
        var trimmed = normalized.TrimEnd('/');
        if (trimmed.Length == 0) return true;
        if (trimmed.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase))
            return true;
        var fileName = trimmed.Split('/')[^1];
        return IgnoredFileNames.Contains(fileName);
    }

    private static void ValidateArchiveEntryPath(string normalized)
    {
        if (normalized.StartsWith('/') || normalized.Contains('\0'))
            throw new InvalidOperationException($"迁移压缩包包含非法路径: {normalized}");

        var trimmed = normalized.TrimEnd('/');
        if (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            throw new InvalidOperationException($"迁移压缩包包含绝对路径: {normalized}");

        foreach (var segment in trimmed.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                throw new InvalidOperationException($"迁移压缩包包含非法路径段: {normalized}");
        }
    }

    private static bool IsZipSymlink(ZipArchiveEntry entry)
    {
        // POSIX file type bits live in the upper 16 bits of ExternalAttributes; 0xA000 is S_IFLNK.
        var mode = (entry.ExternalAttributes >> 16) & 0xF000;
        return mode == 0xA000;
    }

    private static IReadOnlyList<string> ExtractTopLevelNames(IEnumerable<string> relativePaths)
    {
        var names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in relativePaths)
        {
            var first = relative.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(first)) names.Add(first);
        }

        return [.. names];
    }

    private static void SwapDirectory(string stagingDirectory, string targetDirectory)
    {
        string? previousBackup = null;
        if (Directory.Exists(targetDirectory))
        {
            previousBackup = targetDirectory + $".old-{Guid.NewGuid():N}";
            Directory.Move(targetDirectory, previousBackup);
        }

        try
        {
            Directory.Move(stagingDirectory, targetDirectory);
        }
        catch
        {
            if (previousBackup is not null && Directory.Exists(previousBackup))
                Directory.Move(previousBackup, targetDirectory);
            throw;
        }

        if (previousBackup is not null) TryDeleteDirectory(previousBackup);
    }

    private static string? QuarantineFailedPending(string pendingDirectory)
    {
        if (!Directory.Exists(pendingDirectory)) return null;
        var quarantine = pendingDirectory + $"-failed-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";
        try
        {
            Directory.Move(pendingDirectory, quarantine);
            return quarantine;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(Path.Combine(pendingDirectory, PendingMetadataFileName));
            return null;
        }
    }

    private static bool IsUnder(string root, string path)
    {
        var normalizedRoot =
            Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
            Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record CollectedFile(string FullPath, string RelativePath, long Length);
}
