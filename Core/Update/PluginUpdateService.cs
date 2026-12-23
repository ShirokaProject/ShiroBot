using System.Collections.Concurrent;
using System.IO.Compression;
using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Events;
using ShiroBot.Plugins;
using ShiroBot.Plugins.Loading;

namespace ShiroBot.Update;

/// <summary>Package replacement shared by Dashboard installs, console updates and SDK update requests.</summary>
internal static class PluginUpdateService
{
    private const string DisabledPluginSuffix = ".disable";
    private const long MaxPluginUploadBytes = 100L * 1024L * 1024L;
    private const long MaxPluginExtractedBytes = 500L * 1024L * 1024L;
    private const int MaxPluginArchiveEntries = 4096;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> OperationLocks =
        new(StringComparer.OrdinalIgnoreCase);

    internal static SemaphoreSlim GetOperationLock(string id)
    {
        return OperationLocks.GetOrAdd(id.Trim(), _ => new SemaphoreSlim(1, 1));
    }

    /// <summary>Updates an installed plugin from a release asset; the package must be the same plugin.</summary>
    internal static Task<PluginUpdateResult> ApplyAsync(
        PluginManager pluginManager, HostEventDispatcher eventDispatcher, PluginRouteConfig routePolicy,
        string id, string assetUrl, string assetName, string latestVersion,
        CancellationToken cancellationToken = default, PluginNativeAsset? native = null)
    {
        return FindInstalledPath(pluginManager, id) is null
            ? throw new InvalidOperationException($"未找到已安装插件: {id}")
            : InstallFromAssetAsync(pluginManager, eventDispatcher, routePolicy, assetUrl, assetName, null, id,
                cancellationToken, native);
    }

    /// <summary>
    ///     Downloads a plugin package and installs it, replacing an installed copy of the same plugin, then loads it.
    ///     Shared by the console's market install, plugin updates and automatic updates. A replacement that cannot be
    ///     made while the old version runs is staged for the next restart.
    /// </summary>
    /// <param name="native">Optional native.zip from the same release.</param>
    /// <param name="sha256">Hex digest the download must match, as published by the plugin market.</param>
    /// <param name="expectedId">When set, a package for any other plugin is refused.</param>
    /// <param name="pluginManager">Host plugin registry and loader.</param>
    /// <param name="eventDispatcher">Dispatches events to the installed plugin.</param>
    /// <param name="routePolicy">Message routing policy for the installed plugin.</param>
    /// <param name="assetUrl">Download URL of the release asset.</param>
    /// <param name="assetName">Release asset filename used to identify the package format.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    internal static async Task<PluginUpdateResult> InstallFromAssetAsync(
        PluginManager pluginManager, HostEventDispatcher eventDispatcher, PluginRouteConfig routePolicy,
        string assetUrl, string assetName, string? sha256, string? expectedId,
        CancellationToken cancellationToken = default, PluginNativeAsset? native = null)
    {
        var uploadRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "plugin_updates", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(uploadRoot);
            var packagePath = Path.Combine(uploadRoot, Path.GetFileName(assetName));
            var package = await DownloadPluginPackageAsync(pluginManager, assetUrl, packagePath, sha256, native,
                cancellationToken).ConfigureAwait(false);
            return await InstallPackageAsync(pluginManager, eventDispatcher, routePolicy, package, expectedId,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(uploadRoot);
        }
    }

    /// <summary>
    ///     Installs a prepared package, replacing an installed copy of the same plugin, and loads it. A plugin that
    ///     was disabled is updated in place and stays disabled.
    /// </summary>
    internal static async Task<PluginUpdateResult> InstallPackageAsync(
        PluginManager pluginManager, HostEventDispatcher eventDispatcher, PluginRouteConfig routePolicy,
        PluginUploadPackage package, string? expectedId, CancellationToken cancellationToken = default)
    {
        var id = package.Info.Id;
        if (expectedId is not null && !string.Equals(id, expectedId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"更新包的插件 ID {id} 与 {expectedId} 不一致。");

        var gate = GetOperationLock(id);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (StagedComponentUpdates.HasStagedDeletion(pluginManager.PluginRootPath, id))
                throw new InvalidOperationException($"插件 {id} 已登记删除任务，请先重启宿主完成删除，再重新安装。");
            cancellationToken.ThrowIfCancellationRequested();

            var loaded = pluginManager.GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
                string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase));
            var installedPath = loaded?.AssemblyPath ?? FindInstalledPath(pluginManager, id);
            var version = package.Info.Version;
            if (installedPath is not null)
            {
                var retainedBefore = pluginManager.GetRetainedAssemblyCount(id);
                var replacement = await ReplaceInstalledPluginAsync(pluginManager, eventDispatcher, routePolicy,
                    package,
                    new InstalledPluginInfo(installedPath, loaded?.Version ?? ""), loaded, true)
                    .ConfigureAwait(false);
                if (replacement.PendingReason is not null)
                    return new PluginUpdateResult(true, $"插件 {id} 当前版本无法热替换，{version} 已暂存，将在下次重启宿主时替换",
                        replacement.PendingReason);
                // A disabled plugin is updated in place and stays disabled; enabling it is the owner's call.
                if (loaded is null && IsDisabledPath(installedPath))
                {
                    replacement.Commit();
                    DisableInstalledEntry(pluginManager, replacement.EntryPath!);
                    return new PluginUpdateResult(false, $"插件 {id} 已更新到 {version}，仍保持禁用");
                }

                await LoadReplacementAsync(pluginManager, eventDispatcher, routePolicy, id, version, replacement,
                    loaded is not null).ConfigureAwait(false);
                // The old version's code no longer runs, but its assembly stays in memory until the host restarts.
                var retained = pluginManager.GetRetainedAssemblyCount(id) > retainedBefore;
                return new PluginUpdateResult(false, $"插件 {id} 已更新到 {version}", AssemblyRetained: retained);
            }

            InstallUploadedPlugin(pluginManager, package);
            await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, id).ConfigureAwait(false);
            return pluginManager.GetLoadedPluginSnapshot().All(plugin =>
                !string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase))
                ? throw new InvalidOperationException(
                    $"插件 {id} 的包已安装，但加载失败: {pluginManager.GetPluginLoadError(id) ?? "请检查宿主日志。"}")
                : new PluginUpdateResult(false, $"插件 {id} {version} 已安装并加载");
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    ///     Loads a plugin whose files were just replaced. When the new version does not load, the previous files
    ///     are put back and, if it was running, the previous version is loaded again; the failure is then thrown.
    /// </summary>
    internal static async Task LoadReplacementAsync(
        PluginManager pluginManager, HostEventDispatcher eventDispatcher, PluginRouteConfig routePolicy,
        string id, string version, PluginReplacement replacement, bool wasLoaded)
    {
        await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, id).ConfigureAwait(false);
        if (IsLoadedVersion())
        {
            replacement.Commit();
            return;
        }

        var running = pluginManager.GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
            string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase));
        if (running is not null)
        {
            // Something else answered to the name. Keep the new files in place and say what actually runs.
            replacement.Commit();
            throw new InvalidOperationException(
                $"插件 {id} 的新版本 {version} 已安装，但运行的是 {running.Version}（{running.AssemblyPath}），请检查 plugins 目录中是否有重复的插件文件。");
        }

        var loadError = pluginManager.GetPluginLoadError(id) ?? "请检查宿主日志";
        try
        {
            replacement.Rollback();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"插件 {id} 的新版本 {version} 加载失败（{loadError}），恢复旧版本文件也失败: {ex.Message}");
        }

        if (!wasLoaded)
            throw new InvalidOperationException($"插件 {id} 的新版本 {version} 加载失败，已恢复旧版本文件: {loadError}");
        await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, id).ConfigureAwait(false);
        throw new InvalidOperationException(IsLoaded()
            ? $"插件 {id} 的新版本 {version} 加载失败，已恢复并重新加载旧版本: {loadError}"
            : $"插件 {id} 的新版本 {version} 加载失败，旧版本文件已恢复但未能重新加载: {loadError}");

        bool IsLoaded()
        {
            return pluginManager.GetLoadedPluginSnapshot().Any(plugin =>
                string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase));
        }

        // Another copy of the plugin found by its name, e.g. a leftover DLL elsewhere in plugins, is not the update.
        bool IsLoadedVersion()
        {
            return pluginManager.GetLoadedPluginSnapshot().Any(plugin =>
                string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(plugin.Version, version, StringComparison.OrdinalIgnoreCase));
        }
    }

    internal static string? FindDisabledPluginFile(PluginManager pluginManager, string id)
    {
        var pluginRootPath = pluginManager.PluginRootPath;
        var pluginRoot = Path.GetFullPath(pluginRootPath);
        if (!Directory.Exists(pluginRoot)) return null;

        var aliases = GetPluginIdAliases(id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        return Directory.EnumerateFiles(pluginRoot, "*.dll.disable", SearchOption.AllDirectories)
            .Where(path => !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(path =>
            {
                var info = TryProbeDisabledPluginInfo(pluginManager, path);
                var enabledFileName = Path.GetFileNameWithoutExtension(path);
                var fileName = Path.GetFileNameWithoutExtension(enabledFileName);
                var directoryName = new DirectoryInfo(Path.GetDirectoryName(path) ?? pluginRoot).Name;

                return aliases.Contains(fileName) ||
                       aliases.Contains(directoryName) ||
                       (fileName.StartsWith("ShiroBot.", StringComparison.OrdinalIgnoreCase) &&
                        aliases.Contains(fileName["ShiroBot.".Length..])) ||
                       NameMatches(info?.Id, aliases) ||
                       NameMatches(info?.Name, aliases);
            });
    }

    internal static PluginProbeInfo? TryProbeDisabledPluginInfo(PluginManager pluginManager, string disabledPath)
    {
        var tempEnabledPath = disabledPath[..^DisabledPluginSuffix.Length];
        return pluginManager.TryProbePluginInfoFile(disabledPath)
               ?? pluginManager.TryProbePluginInfoFile(tempEnabledPath);
    }

    internal static bool NameMatches(string? candidate, HashSet<string> aliases)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        if (aliases.Contains(candidate)) return true;
        return candidate.StartsWith("ShiroBot.", StringComparison.OrdinalIgnoreCase) &&
               aliases.Contains(candidate["ShiroBot.".Length..]);
    }

    internal static IEnumerable<string> GetPluginIdAliases(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) yield break;

        yield return id;
        const string shiroBotPrefix = "ShiroBot.";
        if (id.StartsWith(shiroBotPrefix, StringComparison.OrdinalIgnoreCase) && id.Length > shiroBotPrefix.Length)
            yield return id[shiroBotPrefix.Length..];
        else
            yield return shiroBotPrefix + id;
    }

    /// <summary>The installed entry DLL of a plugin, loaded or not; a disabled plugin's is the renamed <c>.disable</c> file.</summary>
    private static string? FindInstalledPath(PluginManager pluginManager, string id)
    {
        return pluginManager.GetLoadedPluginSnapshot().FirstOrDefault(plugin =>
                   string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase))?.AssemblyPath
               ?? pluginManager.ResolveFirstPluginLoadCandidate(id)
               ?? FindDisabledPluginFile(pluginManager, id);
    }

    internal static void RestoreDisabledPluginFile(PluginManager pluginManager, string id)
    {
        var disabledPath = FindDisabledPluginFile(pluginManager, id);
        if (disabledPath is null) return;

        var enabledPath = disabledPath[..^DisabledPluginSuffix.Length];
        pluginManager.SuppressWatcherPath(enabledPath);
        File.Move(disabledPath, enabledPath, true);
    }

    internal static bool IsDisabledPath(string path)
    {
        return path.EndsWith(DisabledPluginSuffix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Renames a freshly written entry DLL so the plugin stays disabled, without the watcher loading it.</summary>
    internal static void DisableInstalledEntry(PluginManager pluginManager, string entryPath)
    {
        var disabledPath = entryPath + DisabledPluginSuffix;
        pluginManager.SuppressWatcherPath(entryPath);
        pluginManager.SuppressWatcherPath(disabledPath);
        File.Move(entryPath, disabledPath, true);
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

    private static string AttachmentPath(string root) => Path.Combine(root, "attachment", PluginNativeBundle.FileName);

    internal static async Task<PluginUploadPackage> DownloadPluginPackageAsync(
        PluginManager plugins, string assetUrl, string packagePath, string? sha256, PluginNativeAsset? native,
        CancellationToken cancellationToken)
    {
        var digest = native?.Validate(assetUrl);
        await Updater.DownloadFileAsync(assetUrl, packagePath, cancellationToken, MaxPluginUploadBytes, sha256)
            .ConfigureAwait(false);
        if (native is not null)
        {
            var attachment = AttachmentPath(Path.GetDirectoryName(packagePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(attachment)!);
            await Updater.DownloadFileAsync(native.Url, attachment, cancellationToken, MaxPluginUploadBytes, digest)
                .ConfigureAwait(false);
        }
        return PreparePluginUploadPackage(plugins, packagePath);
    }

    internal static PluginUploadPackage PreparePluginUploadPackage(PluginManager pluginManager, string packagePath)
    {
        if (PluginNativeBundle.IsArchive(Path.GetFileName(packagePath)))
            throw new InvalidOperationException("native.zip 是原生依赖附件，不能作为插件主包安装。");
        var uploadRoot = Path.GetDirectoryName(packagePath)!;
        var attachment = AttachmentPath(uploadRoot);
        if (!File.Exists(attachment)) attachment = null;
        var extension = Path.GetExtension(packagePath);
        if (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase))
        {
            var info = pluginManager.TryProbePluginInfoFile(packagePath)
                       ?? throw new InvalidOperationException("未找到 BotPluginAttribute，文件不是有效插件。");
            pluginManager.ValidateInstallCompatibility(packagePath);
            if (attachment is not null) PluginNativeBundle.Validate(uploadRoot, attachment);
            return new PluginUploadPackage(uploadRoot, packagePath, "dll", info, attachment);
        }

        if (!extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("只支持上传 .dll 或 .zip 插件。");

        var extractRoot = Path.Combine(uploadRoot, "extract");
        Directory.CreateDirectory(extractRoot);
        ExtractZipSafely(packagePath, extractRoot);

        var pluginDlls = Directory.EnumerateFiles(extractRoot, "*.dll", SearchOption.AllDirectories)
            .Select(path => new { Path = path, Info = pluginManager.TryProbePluginInfoFile(path) })
            .Where(item => item.Info is not null)
            .ToArray();

        var package = pluginDlls.Length switch
        {
            0 => throw new InvalidOperationException("压缩包中未找到有效插件 DLL。"),
            > 1 => throw new InvalidOperationException("压缩包中包含多个插件入口 DLL，请一次只上传一个插件。"),
            _ => new PluginUploadPackage(uploadRoot, pluginDlls[0].Path, "zip", pluginDlls[0].Info!, attachment)
        };
        var sourceRoot = GetZipInstallSourceRoot(package.RootPath, package.EntryAssemblyPath);
        var relativeEntry = Path.GetRelativePath(sourceRoot, package.EntryAssemblyPath);
        if (relativeEntry.Contains(Path.DirectorySeparatorChar) ||
            relativeEntry.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException("压缩包的插件入口 DLL 必须位于包根目录或唯一的顶层文件夹中。");

        pluginManager.ValidateInstallCompatibility(package.EntryAssemblyPath);
        PluginNativeBundle.Validate(sourceRoot, attachment);
        return package;
    }

    /// <summary>
    ///     Replaces an installed plugin in place: only the package's files change, so the plugin's data and
    ///     config.toml stay. The package is staged first; when the running version cannot be unloaded or its
    ///     files are locked, the staged package waits for the next start and the current version keeps running.
    /// </summary>
    /// <param name="keepPrevious">
    ///     Keep the replaced files until the caller commits or rolls back the returned replacement; otherwise
    ///     they are dropped before returning.
    /// </param>
    internal static async Task<PluginReplacement> ReplaceInstalledPluginAsync(
        PluginManager pluginManager,
        HostEventDispatcher eventDispatcher,
        PluginRouteConfig routePolicy,
        PluginUploadPackage package,
        InstalledPluginInfo installed,
        LoadedPluginHandle? loaded,
        bool keepPrevious = false)
    {
        pluginManager.ValidateInstallCompatibility(package.EntryAssemblyPath);
        var root = pluginManager.PluginRootPath;
        var id = package.Info.Id;
        if (StagedComponentUpdates.HasStagedDeletion(root, id))
            throw new InvalidOperationException($"插件 {id} 已登记删除任务，请先重启宿主完成删除，再重新安装。");
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var installedPath = Path.GetFullPath(installed.AssemblyPath);
        var installedDirectory =
            Path.GetDirectoryName(installedPath)!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var isRootLevelFile = string.Equals(installedDirectory, rootFull, StringComparison.OrdinalIgnoreCase);
        // A plugin keeps its folder; a legacy DLL directly in the root moves into one named after its id.
        var targetDirectory = isRootLevelFile ? GetPluginInstallDirectory(root, id) : installedDirectory;

        var staging = StagedComponentUpdates.GetStagingDirectory(root, id);
        TryDeleteDirectory(staging);
        var stagedEntry = InstallUploadedPlugin(pluginManager, package, staging);
        StagedComponentUpdates.WriteTarget(staging, targetDirectory);
        if (isRootLevelFile) StagedComponentUpdates.WriteLegacyEntry(staging, installedPath);
        var entryPath = Path.Combine(targetDirectory, Path.GetRelativePath(staging, stagedEntry));

        if (loaded is not null &&
            !await pluginManager.ScheduleUnloadPluginByName(eventDispatcher, loaded.Name).ConfigureAwait(false))
            return await KeepCurrentAsync("当前版本无法卸载（被其他插件依赖，或 OnUnload 执行失败）").ConfigureAwait(false);

        StagedComponentUpdates.PackageApplication applied;
        try
        {
            if (isRootLevelFile)
            {
                // Remove the old root-level file first, so a failure leaves nothing half-moved.
                pluginManager.SuppressWatcherPath(installedPath);
                File.Move(installedPath, installedPath + ".shirobot-old", true);
            }

            pluginManager.SuppressWatcherPath(targetDirectory);
            applied = StagedComponentUpdates.BeginApplyPackage(staging, targetDirectory);
            pluginManager.SuppressWatcherPath(entryPath);
            TryDeleteDirectory(staging);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (isRootLevelFile && File.Exists(installedPath + ".shirobot-old") && !File.Exists(installedPath))
                File.Move(installedPath + ".shirobot-old", installedPath);
            return await KeepCurrentAsync(ex.Message).ConfigureAwait(false);
        }

        var replacement = new PluginReplacement(entryPath, null, Commit, Rollback);
        if (!keepPrevious) replacement.Commit();
        return replacement;

        void Commit()
        {
            applied.Commit();
            // A disabled install is a renamed copy of the entry DLL, not one of the package's files.
            if (!isRootLevelFile && installedPath.EndsWith(DisabledPluginSuffix, StringComparison.OrdinalIgnoreCase))
                TryDeleteFile(installedPath);
            if (isRootLevelFile) TryDeleteFile(installedPath + ".shirobot-old");
        }

        void Rollback()
        {
            pluginManager.SuppressWatcherPath(targetDirectory);
            applied.Rollback();
            if (isRootLevelFile && File.Exists(installedPath + ".shirobot-old"))
            {
                pluginManager.SuppressWatcherPath(installedPath);
                File.Move(installedPath + ".shirobot-old", installedPath, true);
            }

            pluginManager.SuppressWatcherPath(targetDirectory);
        }

        static void TryDeleteFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        async Task<PluginReplacement> KeepCurrentAsync(string reason)
        {
            if (loaded is not null && pluginManager.GetLoadedPluginSnapshot().All(plugin =>
                    !string.Equals(plugin.Name, id, StringComparison.OrdinalIgnoreCase)))
                await pluginManager.ScheduleLoadPluginByName(eventDispatcher, routePolicy, id).ConfigureAwait(false);

            return new PluginReplacement(null, reason);
        }
    }

    /// <param name="targetRootOverride">Install somewhere else than the plugin's directory, e.g. a staging folder.</param>
    /// <param name="pluginManager">Host plugin registry and loader.</param>
    /// <param name="package">Prepared plugin package to install.</param>
    internal static string InstallUploadedPlugin(PluginManager pluginManager, PluginUploadPackage package,
        string? targetRootOverride = null)
    {
        pluginManager.ValidateInstallCompatibility(package.EntryAssemblyPath);
        var pluginRootPath = pluginManager.PluginRootPath;
        Directory.CreateDirectory(pluginRootPath);
        var targetRoot = targetRootOverride ?? GetPluginInstallDirectory(pluginRootPath, package.Info.Id);
        pluginManager.SuppressWatcherPath(targetRoot);
        if (package.Type == "dll" && package.Attachment is null)
        {
            Directory.CreateDirectory(targetRoot);
            var targetPath = Path.Combine(targetRoot, Path.GetFileName(package.EntryAssemblyPath));
            // The caller loads the plugin itself; without this the file watcher
            // would queue a second, redundant load for the same assembly.
            pluginManager.SuppressWatcherPath(targetPath);
            File.Copy(package.EntryAssemblyPath, targetPath, true);
            File.WriteAllLines(Path.Combine(targetRoot, StagedComponentUpdates.PackageFilesName),
                [Path.GetFileName(targetPath)]);
            pluginManager.SuppressWatcherPath(targetPath);
            pluginManager.SuppressWatcherPath(targetRoot);
            return targetPath;
        }

        // Stage both files together so replacement, rollback and removal use one package manifest.
        var sourceRoot = package.Type == "dll"
            ? Path.Combine(package.RootPath, "extract")
            : GetZipInstallSourceRoot(package.RootPath, package.EntryAssemblyPath);
        if (package.Type == "dll")
        {
            Directory.CreateDirectory(sourceRoot);
            File.Copy(package.EntryAssemblyPath, Path.Combine(sourceRoot, Path.GetFileName(package.EntryAssemblyPath)));
        }
        if (package.Attachment is not null)
            File.Copy(package.Attachment, Path.Combine(sourceRoot, PluginNativeBundle.FileName));
        StagedComponentUpdates.ApplyPackage(sourceRoot, targetRoot);
        // Restart the window so it is measured from the last write, not the first.
        pluginManager.SuppressWatcherPath(targetRoot);
        return Path.Combine(targetRoot, Path.GetFileName(package.EntryAssemblyPath));
    }

    private static string GetPluginInstallDirectory(string pluginRootPath, string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || pluginId is "." or ".." ||
            pluginId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            pluginId.Contains(Path.DirectorySeparatorChar) || pluginId.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException("插件 ID 不能用于安装目录名。");

        return Path.Combine(pluginRootPath, pluginId);
    }

    private static string GetZipInstallSourceRoot(string uploadRoot, string entryAssemblyPath)
    {
        var extractRoot = Path.Combine(uploadRoot, "extract");
        var relativeEntry = Path.GetRelativePath(extractRoot, entryAssemblyPath);
        var firstSeparator = relativeEntry.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
        if (firstSeparator <= 0) return extractRoot;

        var firstSegment = relativeEntry[..firstSeparator];
        var topLevelDirectories = Directory.EnumerateDirectories(extractRoot).Select(Path.GetFileName).ToArray();
        var topLevelFiles = Directory.EnumerateFiles(extractRoot).ToArray();
        return topLevelDirectories.Length == 1 && topLevelFiles.Length == 0 &&
               string.Equals(topLevelDirectories[0], firstSegment, StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(extractRoot, firstSegment)
            : extractRoot;
    }

    private static void ExtractZipSafely(string zipPath, string destinationRoot)
    {
        var normalizedDestination = Path.GetFullPath(destinationRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxPluginArchiveEntries)
            throw new InvalidOperationException($"压缩包文件数量超过限制: {archive.Entries.Count} > {MaxPluginArchiveEntries}");

        long totalUncompressedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > MaxPluginExtractedBytes - totalUncompressedBytes)
                throw new InvalidOperationException($"压缩包解压后大小超过限制: {MaxPluginExtractedBytes}");
            totalUncompressedBytes += entry.Length;

            var destinationPath = Path.GetFullPath(Path.Combine(normalizedDestination, entry.FullName));
            if (!destinationPath.StartsWith(normalizedDestination + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(destinationPath, normalizedDestination, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("压缩包包含非法路径。");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            entry.ExtractToFile(destinationPath, true);
        }
    }

    internal sealed record InstalledPluginInfo(string AssemblyPath, string Version);

    internal sealed record PluginUploadPackage(
        string RootPath,
        string EntryAssemblyPath,
        string Type,
        PluginProbeInfo Info,
        string? Attachment = null);

    /// <param name="AssemblyRetained">The update went live, but the replaced version's assembly is still referenced.</param>
    internal sealed record PluginUpdateResult(
        bool PendingRestart,
        string Message,
        string? Reason = null,
        bool AssemblyRetained = false);

    /// <summary>
    ///     Outcome of replacing an installed plugin's files. With <c>keepPrevious</c>, call <see cref="Commit" />
    ///     once the new version runs or <see cref="Rollback" /> to put the previous files back.
    /// </summary>
    internal sealed record PluginReplacement(
        string? EntryPath,
        string? PendingReason,
        Action? CommitAction = null,
        Action? RollbackAction = null)
    {
        public void Commit()
        {
            CommitAction?.Invoke();
        }

        public void Rollback()
        {
            RollbackAction?.Invoke();
        }
    }
}
