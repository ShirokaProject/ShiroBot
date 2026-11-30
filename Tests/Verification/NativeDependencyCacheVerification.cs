using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using ShiroBot.Plugins.Loading;

namespace ShiroBot.Verification;

/// <summary>
/// Plugins and adapters share one native cache: a package version is downloaded once however many components
/// need it, and startup removes the versions nothing installed needs any more.
/// </summary>
internal static class NativeDependencyCacheVerification
{
    private const string PackageId = "ShiroBot.Verification.Native";

    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "ShiroBot.NativeCacheVerification", Guid.NewGuid().ToString("N"));
        var plugins = Path.Combine(root, "plugins");
        var adapters = Path.Combine(root, "adapters");
        var packages = Path.Combine(root, "feed");
        Directory.CreateDirectory(packages);

        var originalRoot = PluginRuntimeDependencyManager.CacheRoot;
        var originalDownload = PluginRuntimeDependencyManager.DownloadPackage;
        var downloads = new Dictionary<string, int>();
        var feed = new Dictionary<string, string>();
        PluginRuntimeDependencyManager.CacheRoot = Path.Combine(root, "cache", "native");
        PluginRuntimeDependencyManager.DownloadPackage = async (uri, destination, cancellationToken) =>
        {
            var name = Path.GetFileName(uri.AbsolutePath);
            lock (downloads) downloads[name] = downloads.GetValueOrDefault(name) + 1;
            // Long enough for a second loader to arrive while the first is still downloading.
            await Task.Delay(200, cancellationToken);
            File.Copy(feed[name], destination, true);
        };

        try
        {
            var v1 = Package("1.0.0", "v1");
            var v2 = Package("2.0.0", "v2");

            var first = Component(Path.Combine(plugins, "First"), "First", v1);
            var second = Component(Path.Combine(plugins, "Second"), "Second", v1);
            var layouts = await Task.WhenAll(
                PluginRuntimeDependencyManager.PrepareAsync(first),
                PluginRuntimeDependencyManager.PrepareAsync(second));
            if (downloads.GetValueOrDefault("shirobot.verification.native.1.0.0.nupkg") != 1)
                throw new Exception("Two plugins needing the same native package downloaded it more than once.");
            var shared = layouts[0].ResolveNativeAsset("verification") ??
                         throw new Exception("The prepared layout does not resolve the native library.");
            if (layouts[1].ResolveNativeAsset("verification") != shared ||
                !shared.StartsWith(PluginRuntimeDependencyManager.CacheRoot, StringComparison.Ordinal) ||
                File.ReadAllText(shared) != "v1")
                throw new Exception("Plugins needing the same native package do not share one cached copy.");
            if (Directory.Exists(Path.Combine(plugins, "First", ".shirobot")))
                throw new Exception("Native files are still written into the plugin folder.");

            // Already cached: a later load, such as a reload, downloads nothing.
            await PluginRuntimeDependencyManager.PrepareAsync(first);
            if (downloads.Values.Sum() != 1) throw new Exception("A cached native package was downloaded again.");

            // Same ID and version republished with other content, as a private feed can.
            var v1Other = Package("1.0.0", "v1 from another feed");
            var other = Component(Path.Combine(adapters, "Other"), "Other", v1Other);
            var otherAsset = (await PluginRuntimeDependencyManager.PrepareAsync(other)).ResolveNativeAsset("verification")!;
            if (otherAsset == shared || File.ReadAllText(otherAsset) != "v1 from another feed" ||
                File.ReadAllText(shared) != "v1")
                throw new Exception("Two packages with the same ID and version overwrote each other.");

            var removedPlugin = Component(Path.Combine(plugins, "Removed"), "Removed", v2);
            var removedAsset =
                (await PluginRuntimeDependencyManager.PrepareAsync(removedPlugin)).ResolveNativeAsset("verification")!;
            Directory.Delete(Path.Combine(plugins, "Removed"), true);

            // Leftovers: an older host's per-plugin cache, an interrupted download, and a non-.NET DLL.
            var legacy = Path.Combine(plugins, "First", ".shirobot", "native", "old", "1.0.0", "any");
            Directory.CreateDirectory(legacy);
            File.WriteAllText(Path.Combine(legacy, "old.dll"), "old");
            var sharedLeaf = Path.GetDirectoryName(shared)!;
            var partial = Path.Combine(Path.GetDirectoryName(sharedLeaf)!, "x.nupkg");
            File.WriteAllText(partial, "partial");
            var staging = sharedLeaf + ".staging-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            File.WriteAllText(Path.Combine(plugins, "First", "libnative.dll"), "not a managed assembly");

            var cleanup = PluginRuntimeDependencyManager.CollectUnused([plugins, adapters]);
            if (cleanup.Failed.Count != 0)
                throw new Exception("Native cache cleanup failed: " +
                                    string.Join("; ", cleanup.Failed.Select(f => $"{f.Path}: {f.Error}")));
            if (!File.Exists(shared) || !File.Exists(otherAsset))
                throw new Exception("Native cache cleanup removed a package an installed component needs.");
            if (Directory.Exists(Path.Combine(PluginRuntimeDependencyManager.CacheRoot, PackageId.ToLowerInvariant(),
                    "2.0.0")) || File.Exists(removedAsset))
                throw new Exception("Native cache cleanup kept a version no installed component needs.");
            if (File.Exists(partial) || Directory.Exists(staging))
                throw new Exception("Native cache cleanup kept an interrupted download.");
            if (Directory.Exists(Path.Combine(plugins, "First", ".shirobot")))
                throw new Exception("The per-plugin native cache of an older host was not removed.");

            // Nothing left to remove on the next start.
            if (PluginRuntimeDependencyManager.CollectUnused([plugins, adapters]) is not { Removed: 0, Failed.Count: 0 })
                throw new Exception("A second cleanup removed or failed on a clean cache.");

            Console.WriteLine("native dependency cache verification passed");
        }
        finally
        {
            PluginRuntimeDependencyManager.CacheRoot = originalRoot;
            PluginRuntimeDependencyManager.DownloadPackage = originalDownload;
            try
            {
                Directory.Delete(root, true);
            }
            catch
            {
                // Temporary verification files.
            }
        }

        (string Version, string Sha512) Package(string version, string content)
        {
            var name = $"{PackageId.ToLowerInvariant()}.{version}.nupkg";
            var path = Path.Combine(packages, content.GetHashCode().ToString("x") + name);
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                using var writer = new StreamWriter(archive.CreateEntry(AssetPath).Open());
                writer.Write(content);
            }

            feed[name] = path;
            return (version, Convert.ToBase64String(SHA512.HashData(File.ReadAllBytes(path))));
        }
    }

    private static string AssetPath => $"runtimes/{RuntimeInformation.RuntimeIdentifier}/native/libverification.so";

    /// <summary>A managed DLL carrying the native manifest that SDK packaging embeds in a plugin.</summary>
    private static string Component(string directory, string name, (string Version, string Sha512) package)
    {
        Directory.CreateDirectory(directory);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1,
            source = "https://packages.invalid/v3-flatcontainer",
            packages = new[]
            {
                new
                {
                    id = PackageId,
                    version = package.Version,
                    sha512 = package.Sha512,
                    assets = new[] { new { rid = RuntimeInformation.RuntimeIdentifier, path = AssetPath } }
                }
            }
        });

        var assembly = new PersistedAssemblyBuilder(new AssemblyName(name), typeof(object).Assembly);
        assembly.DefineDynamicModule(name).DefineType(name + ".Marker", TypeAttributes.Public).CreateType();
        var metadata = assembly.GenerateMetadata(out var il, out var fieldData);
        var resources = new BlobBuilder();
        metadata.AddManifestResource(ManifestResourceAttributes.Public,
            metadata.GetOrAddString("ShiroBot.PluginRuntimeManifest.json"), default, (uint)resources.Count);
        resources.WriteInt32(manifest.Length);
        resources.WriteBytes(manifest);

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), il,
            fieldData, resources).Serialize(image);
        var path = Path.Combine(directory, name + ".dll");
        File.WriteAllBytes(path, image.ToArray());
        return path;
    }
}
