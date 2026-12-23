using System.Collections.Concurrent;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Terminal;

namespace ShiroBot.Plugins.Loading;

internal sealed class PluginDependencyLayout
{
    private readonly Dictionary<string, string> _nativeAssets;

    public PluginDependencyLayout(IEnumerable<string> nativeAssets)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var nativeAsset in nativeAssets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var fullPath = Path.GetFullPath(nativeAsset);
            foreach (var alias in GetNativeAliases(Path.GetFileName(fullPath))) aliases.TryAdd(alias, fullPath);
        }

        _nativeAssets = aliases;
    }

    public static PluginDependencyLayout Empty { get; } = new([]);

    internal PluginDependencyLayout WithBundledAssets(IReadOnlyList<string> files) =>
        files.Count == 0 ? this : new PluginDependencyLayout(_nativeAssets.Values.Concat(files));

    public string? ResolveNativeAsset(string unmanagedDllName)
    {
        if (_nativeAssets.TryGetValue(unmanagedDllName, out var exactPath)) return exactPath;

        foreach (var candidate in GetNativeAliases(unmanagedDllName))
            if (_nativeAssets.TryGetValue(candidate, out var path))
                return path;

        return null;
    }

    private static IEnumerable<string> GetNativeAliases(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) yield break;

        yield return fileName;

        var name = fileName;
        foreach (var extension in new[] { ".dll", ".dylib", ".so" })
        {
            var extensionIndex = name.IndexOf(extension, StringComparison.OrdinalIgnoreCase);
            if (extensionIndex <= 0) continue;

            name = name[..extensionIndex];
            yield return name;
            break;
        }

        if (name.StartsWith("lib", StringComparison.OrdinalIgnoreCase) && name.Length > 3) yield return name[3..];
    }
}

internal static class PluginRuntimeDependencyManager
{
    private const string ManifestResourceName = "ShiroBot.PluginRuntimeManifest.json";
    private const string CompleteMarkerName = ".complete";

    private static readonly HttpClient HttpClient = new()
    {
        Timeout = TimeSpan.FromMinutes(5)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    // Plugins and adapters load concurrently; the second one to need a package waits for the first download.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PackageLocks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Shared by every plugin and adapter: one package version is downloaded and extracted once, at
    /// cache/native/&lt;id&gt;/&lt;version&gt;/&lt;sha512 prefix&gt;/&lt;rid&gt;.
    /// </summary>
    internal static string CacheRoot { get; set; } = Path.Combine(HostPaths.Root, "cache", "native");

    /// <summary>Downloads a package to a file; replaceable so verification runs without a package source.</summary>
    internal static Func<Uri, string, CancellationToken, Task> DownloadPackage { get; set; } = DownloadPackageAsync;

    public static async Task<PluginDependencyLayout> PrepareAsync(
        string pluginAssemblyPath,
        CancellationToken cancellationToken = default)
    {
        var manifest = ReadManifest(pluginAssemblyPath);
        if (manifest is null) return PluginDependencyLayout.Empty;

        var packageSource = GetPackageSource(manifest);
        var runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;
        var extractedAssets = new List<string>();
        var selectedPackageCount = 0;

        foreach (var package in manifest.Packages)
        {
            var selectedAssets = SelectAssets(package.Assets, runtimeIdentifier);
            if (selectedAssets.Length == 0) continue;

            selectedPackageCount++;
            extractedAssets.AddRange(await EnsurePackageAssetsAsync(
                packageSource,
                package,
                selectedAssets,
                runtimeIdentifier,
                cancellationToken).ConfigureAwait(false));
        }

        if (manifest.Packages.Count <= 0 || selectedPackageCount != 0)
        {
            return new PluginDependencyLayout(extractedAssets);
        }

        {
            var supportedRids = manifest.Packages
                .SelectMany(package => package.Assets)
                .Select(asset => asset.Rid)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(rid => rid, StringComparer.OrdinalIgnoreCase);
            throw new PlatformNotSupportedException(
                $"插件没有适用于 {runtimeIdentifier} 的 native 依赖。支持: {string.Join(", ", supportedRids)}");
        }
    }

    private static PluginRuntimeAsset[] SelectAssets(
        IReadOnlyList<PluginRuntimeAsset> assets,
        string runtimeIdentifier)
    {
        foreach (var rid in EnumerateRidCandidates(runtimeIdentifier))
        {
            var matches = assets
                .Where(asset => string.Equals(asset.Rid, rid, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length > 0) return matches;
        }

        return [];
    }

    internal static IEnumerable<string> EnumerateRidCandidates(string runtimeIdentifier)
    {
        yield return runtimeIdentifier;

        if (runtimeIdentifier.StartsWith("linux-musl-", StringComparison.OrdinalIgnoreCase))
            yield return "linux-musl";
        else if (runtimeIdentifier.StartsWith("linux-", StringComparison.OrdinalIgnoreCase))
            yield return "linux";
        else if (runtimeIdentifier.StartsWith("osx-", StringComparison.OrdinalIgnoreCase))
            yield return "osx";
        else if (runtimeIdentifier.StartsWith("win-", StringComparison.OrdinalIgnoreCase)) yield return "win";

        yield return "any";
    }

    /// <summary>
    /// Deletes everything under <see cref="CacheRoot"/> that no installed plugin or adapter needs on this
    /// platform, and the per-component caches older hosts kept in &lt;component&gt;/.shirobot/native.
    /// Runs at startup before anything is loaded: a loaded native library stays mapped until the process
    /// exits, and Windows refuses to delete it. A folder that cannot be deleted is retried next start.
    /// </summary>
    internal static NativeCacheCleanupResult CollectUnused(IEnumerable<string> componentRoots)
    {
        var roots = componentRoots.Where(Directory.Exists).Select(Path.GetFullPath).ToArray();
        var failed = new List<(string Path, string Error)>();
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtimeIdentifier = RuntimeInformation.RuntimeIdentifier;

        foreach (var root in roots)
        foreach (var legacy in EnumerateLegacyCaches(root))
            TryDelete(legacy, failed, true);

        try
        {
            foreach (var root in roots)
            foreach (var dll in EnumerateComponentAssemblies(root))
                try
                {
                    var manifest = ReadManifest(dll);
                    if (manifest is null) continue;
                    foreach (var package in manifest.Packages)
                        if (SelectAssets(package.Assets, runtimeIdentifier).Length > 0)
                            referenced.Add(GetCacheDirectory(package, runtimeIdentifier));
                }
                catch (Exception e) when (e is BadImageFormatException or InvalidOperationException or JsonException)
                {
                    // Not a .NET assembly (e.g. a native library), or a manifest this host cannot load anyway:
                    // PrepareAsync would reject it, so it needs nothing from the cache.
                }
        }
        catch (Exception e)
        {
            // An unreadable folder or file may hide references, so nothing is provably unused.
            return new NativeCacheCleanupResult(0, [(CacheRoot, e.Message)]);
        }

        var removed = 0;
        if (Directory.Exists(CacheRoot)) Sweep(Path.GetFullPath(CacheRoot));
        return new NativeCacheCleanupResult(removed, failed);

        void Sweep(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var path = Path.GetFullPath(entry);
                if (referenced.Contains(path)) continue;
                var prefix = path + Path.DirectorySeparatorChar;
                if (Directory.Exists(path) && !IsReparsePoint(path) &&
                    referenced.Any(kept => kept.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                {
                    Sweep(path);
                    continue;
                }

                if (TryDelete(path, failed, Directory.Exists(path))) removed++;
            }
        }
    }

    private static IEnumerable<string> EnumerateLegacyCaches(string componentRoot)
    {
        foreach (var directory in Directory.EnumerateDirectories(componentRoot))
        {
            if (Path.GetFileName(directory).StartsWith('.') || IsReparsePoint(directory)) continue;
            var legacy = Path.Combine(directory, ".shirobot", "native");
            if (Directory.Exists(legacy)) yield return legacy;
        }
    }

    // Entry DLLs live in the root itself or one folder down; .update, .shirobot and other dot folders hold no
    // installed component (staged updates and deletions are applied before the cleanup runs).
    private static IEnumerable<string> EnumerateComponentAssemblies(string componentRoot)
    {
        foreach (var dll in Directory.EnumerateFiles(componentRoot, "*.dll", SearchOption.TopDirectoryOnly))
            yield return dll;
        foreach (var directory in Directory.EnumerateDirectories(componentRoot))
        {
            if (Path.GetFileName(directory).StartsWith('.') || IsReparsePoint(directory)) continue;
            foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
                yield return dll;
        }
    }

    private static bool TryDelete(string path, List<(string Path, string Error)> failed, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.Delete(path, true);
                var parent = Path.GetDirectoryName(path);
                // Drop the .shirobot folder a legacy cache leaves empty.
                if (parent is not null && Path.GetFileName(parent) == ".shirobot" &&
                    !Directory.EnumerateFileSystemEntries(parent).Any())
                    Directory.Delete(parent);
            }
            else
            {
                File.Delete(path);
            }

            return true;
        }
        catch (Exception e)
        {
            failed.Add((path, e.Message));
            return false;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private static PluginRuntimeManifest? ReadManifest(string assemblyPath)
    {
        var manifestBytes = TryReadEmbeddedManifest(assemblyPath);
        if (manifestBytes is null) return null;

        var manifest = JsonSerializer.Deserialize<PluginRuntimeManifest>(manifestBytes, JsonOptions)
                       ?? throw new InvalidOperationException("插件 native 依赖清单为空。");
        if (manifest.SchemaVersion != 1)
            throw new InvalidOperationException($"不支持的插件 native 依赖清单版本: {manifest.SchemaVersion}");
        foreach (var package in manifest.Packages) ValidatePackageIdentity(package);
        return manifest;
    }

    private static Uri GetPackageSource(PluginRuntimeManifest manifest)
    {
        if (!Uri.TryCreate(manifest.Source, UriKind.Absolute, out var packageSource) ||
            packageSource.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"插件 native NuGet 源必须是 HTTPS 地址: {manifest.Source}");
        return packageSource;
    }

    // The SHA512 prefix keeps two packages that share an ID and version but come from different sources
    // (a private feed can republish a version) from overwriting each other's files.
    private static string GetCacheDirectory(PluginRuntimePackage package, string runtimeIdentifier)
    {
        if (string.IsNullOrWhiteSpace(package.Sha512))
            throw new InvalidOperationException("插件 native NuGet 依赖缺少 SHA512，已拒绝下载。");

        byte[] hash;
        try
        {
            hash = Convert.FromBase64String(package.Sha512);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException($"NuGet 包 {package.Id} {package.Version} 的 SHA512 无效。");
        }

        if (hash.Length != SHA512.HashSizeInBytes)
            throw new InvalidOperationException($"NuGet 包 {package.Id} {package.Version} 的 SHA512 无效。");

        return Path.Combine(
            Path.GetFullPath(CacheRoot),
            package.Id.ToLowerInvariant(),
            package.Version.ToLowerInvariant(),
            Convert.ToHexStringLower(hash, 0, 8),
            runtimeIdentifier);
    }

    private static async Task<IReadOnlyList<string>> EnsurePackageAssetsAsync(
        Uri packageSource,
        PluginRuntimePackage package,
        IReadOnlyList<PluginRuntimeAsset> selectedAssets,
        string runtimeIdentifier,
        CancellationToken cancellationToken)
    {
        var cacheDirectory = GetCacheDirectory(package, runtimeIdentifier);
        var packageLock = PackageLocks.GetOrAdd(cacheDirectory, _ => new SemaphoreSlim(1, 1));
        await packageLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await EnsurePackageAssetsLockedAsync(
                packageSource, package, selectedAssets, runtimeIdentifier, cacheDirectory,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            packageLock.Release();
        }
    }

    private static async Task<IReadOnlyList<string>> EnsurePackageAssetsLockedAsync(
        Uri packageSource,
        PluginRuntimePackage package,
        IReadOnlyList<PluginRuntimeAsset> selectedAssets,
        string runtimeIdentifier,
        string cacheDirectory,
        CancellationToken cancellationToken)
    {
        var packageIdLower = package.Id.ToLowerInvariant();
        var versionLower = package.Version.ToLowerInvariant();
        var markerPath = Path.Combine(cacheDirectory, CompleteMarkerName);
        var expectedFiles = selectedAssets
            .Select(asset => Path.Combine(cacheDirectory, Path.GetFileName(asset.Path)))
            .ToArray();

        if (File.Exists(markerPath) &&
            string.Equals((await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false)).Trim(),
                package.Sha512, StringComparison.Ordinal) &&
            expectedFiles.All(File.Exists))
            return expectedFiles;

        var cacheParent = Path.GetDirectoryName(cacheDirectory)
                          ?? throw new InvalidOperationException("无法确定插件 native 缓存目录。");
        Directory.CreateDirectory(cacheParent);

        var stagingDirectory = cacheDirectory + ".staging-" + Guid.NewGuid().ToString("N");
        var packagePath = Path.Combine(cacheParent, $"{packageIdLower}.{versionLower}.{Guid.NewGuid():N}.nupkg");
        try
        {
            var packageUri = new Uri(
                packageSource.ToString().TrimEnd('/') +
                $"/{Uri.EscapeDataString(packageIdLower)}/{Uri.EscapeDataString(versionLower)}/{Uri.EscapeDataString(packageIdLower)}.{Uri.EscapeDataString(versionLower)}.nupkg");

            ConsoleOutput.Info($"正在下载插件 native 依赖: {package.Id} {package.Version} ({runtimeIdentifier})");
            await DownloadPackage(packageUri, packagePath, cancellationToken).ConfigureAwait(false);
            await VerifyPackageHashAsync(packagePath, package.Sha512, cancellationToken).ConfigureAwait(false);

            Directory.CreateDirectory(stagingDirectory);
            await using (var archive =
                         await ZipFile.OpenReadAsync(packagePath, cancellationToken).ConfigureAwait(false))
            {
                foreach (var asset in selectedAssets)
                {
                    var entry = archive.Entries.FirstOrDefault(candidate =>
                                    string.Equals(NormalizePackagePath(candidate.FullName),
                                        NormalizePackagePath(asset.Path), StringComparison.OrdinalIgnoreCase))
                                ?? throw new InvalidOperationException(
                                    $"NuGet 包 {package.Id} {package.Version} 中缺少 native 文件: {asset.Path}");
                    var destinationPath = Path.Combine(stagingDirectory, Path.GetFileName(asset.Path));
                    await entry.ExtractToFileAsync(destinationPath, true, cancellationToken).ConfigureAwait(false);
                }
            }

            await File.WriteAllTextAsync(
                Path.Combine(stagingDirectory, CompleteMarkerName),
                package.Sha512,
                cancellationToken).ConfigureAwait(false);

            if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true);
            Directory.Move(stagingDirectory, cacheDirectory);
            ConsoleOutput.Success($"插件 native 依赖已准备: {package.Id} {package.Version} ({runtimeIdentifier})");
            return expectedFiles;
        }
        finally
        {
            TryDeleteFile(packagePath);
            TryDeleteDirectory(stagingDirectory);
        }
    }

    private static async Task DownloadPackageAsync(
        Uri packageUri,
        string packagePath,
        CancellationToken cancellationToken)
    {
        using var response = await HttpClient.GetAsync(
            packageUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = File.Create(packagePath);
        await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifyPackageHashAsync(
        string packagePath,
        string expectedSha512,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expectedSha512))
            throw new InvalidOperationException("插件 native NuGet 依赖缺少 SHA512，已拒绝下载。");

        await using var stream = File.OpenRead(packagePath);
        using var sha512 = SHA512.Create();
        var actualHash =
            Convert.ToBase64String(await sha512.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!CryptographicOperations.FixedTimeEquals(
                Convert.FromBase64String(actualHash),
                Convert.FromBase64String(expectedSha512)))
            throw new InvalidDataException("插件 native NuGet 包 SHA512 校验失败。");
    }

    private static void ValidatePackageIdentity(PluginRuntimePackage package)
    {
        if (string.IsNullOrWhiteSpace(package.Id) ||
            package.Id.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')))
            throw new InvalidOperationException($"非法 NuGet 包 ID: {package.Id}");

        if (string.IsNullOrWhiteSpace(package.Version) ||
            package.Version.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '+')))
            throw new InvalidOperationException($"非法 NuGet 包版本: {package.Version}");
    }

    private static byte[]? TryReadEmbeddedManifest(string assemblyPath)
    {
        using var stream = File.OpenRead(assemblyPath);
        using var peReader = new PEReader(stream);
        if (!peReader.HasMetadata || peReader.PEHeaders.CorHeader is null) return null;

        var metadataReader = peReader.GetMetadataReader();
        foreach (var resourceHandle in metadataReader.ManifestResources)
        {
            var resource = metadataReader.GetManifestResource(resourceHandle);
            if (!resource.Implementation.IsNil ||
                !string.Equals(metadataReader.GetString(resource.Name), ManifestResourceName, StringComparison.Ordinal))
                continue;

            var resourcesDirectory = peReader.PEHeaders.CorHeader.ResourcesDirectory;
            var section = peReader.GetSectionData(resourcesDirectory.RelativeVirtualAddress);
            var offset = checked((int)resource.Offset);
            var reader = section.GetReader(offset, section.Length - offset);
            var length = reader.ReadInt32();
            if (length < 0 || length > reader.RemainingBytes)
                throw new BadImageFormatException("插件 native 依赖清单资源长度无效。");

            return reader.ReadBytes(length);
        }

        return null;
    }

    private static string NormalizePackagePath(string path)
    {
        return path.Replace('\\', '/').TrimStart('/');
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Temporary package cleanup is best effort.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch
        {
            // Staging cleanup is best effort.
        }
    }

    internal sealed record NativeCacheCleanupResult(int Removed, IReadOnlyList<(string Path, string Error)> Failed);

    private sealed record PluginRuntimeManifest(
        int SchemaVersion,
        string Source,
        IReadOnlyList<PluginRuntimePackage> Packages);

    // Constructed by configuration/JSON deserialization.
    // ReSharper disable once ClassNeverInstantiated.Local
    private sealed record PluginRuntimePackage(
        string Id,
        string Version,
        string Sha512,
        IReadOnlyList<PluginRuntimeAsset> Assets);

    // Constructed by configuration/JSON deserialization.
    // ReSharper disable once ClassNeverInstantiated.Local
    private sealed record PluginRuntimeAsset(string Rid, string Path);
}