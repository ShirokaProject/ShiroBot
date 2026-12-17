using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShiroBot.Adapters.Compatibility;
using ShiroBot.Components.Updates;

namespace ShiroBot.Adapters;

/// <summary>Reads installed package metadata and maintains its disposable disk cache.</summary>
internal sealed class AdapterPackageCatalog(string root)
{
    public IEnumerable<InstalledAdapterPackage> List() => Directory.Exists(root)
        ? Directory.EnumerateDirectories(root).Select(Read).OfType<InstalledAdapterPackage>()
            .OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase)
        : [];

    public InstalledAdapterPackage? Read(string directory)
    {
        try
        {
            var id = Path.GetFileName(directory);
            if (id.StartsWith('.') || StagedComponentUpdates.HasStagedDeletion(root, id)) return null;
            var files = Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories)
                .OrderBy(path => path, StringComparer.Ordinal).Select(path => new FileInfo(path))
                .Select(file => new AssemblyStamp(Path.GetRelativePath(directory, file.FullName), file.Length,
                    file.LastWriteTimeUtc.Ticks)).ToArray();
            var cachePath = CachePath(directory);
            var manifest = ReadCache(cachePath, files);
            if (manifest is null || !string.Equals(manifest.Id, id, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(manifest.Entry) || files.All(file => file.Path != manifest.Entry))
            {
                var entries = files.Select(file => (file.Path,
                        Metadata: AdapterContractProbe.ReadMetadata(Path.Combine(directory, file.Path))))
                    .Where(entry => entry.Metadata is not null).ToArray();
                if (entries.Length != 1 || !entries[0].Metadata!.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
                    return null;
                var metadata = entries[0].Metadata!;
                manifest = new AdapterManifest(metadata.Id, entries[0].Path, metadata.Name, metadata.Version,
                    metadata.Description, metadata.Protocol);
                WriteCache(cachePath, new AdapterMetadataCache(manifest, files));
            }

            DeleteCacheFile(Path.Combine(directory, "adapter.json"));
            return new InstalledAdapterPackage(manifest.Id, Path.Combine(directory, manifest.Entry), false,
                manifest.Name ?? manifest.Id, manifest.Version ?? "1.0.0", manifest.Description, manifest.Platform);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return null;
        }
    }

    public void Invalidate(string directory) => DeleteCacheFile(CachePath(directory));

    private string CachePath(string directory)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(directory))));
        return Path.Combine(Path.GetDirectoryName(root)!, "cache", "adapters", key + ".json");
    }

    private static AdapterManifest? ReadCache(string path, AssemblyStamp[] files)
    {
        try
        {
            if (File.Exists(path))
            {
                var cached = JsonSerializer.Deserialize<AdapterMetadataCache>(File.ReadAllText(path));
                if (cached?.Files is not null && cached.Files.SequenceEqual(files)) return cached.Manifest;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return null;
    }

    private static void WriteCache(string path, AdapterMetadataCache cache)
    {
        var temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temporary, JsonSerializer.Serialize(cache));
            File.Move(temporary, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            DeleteCacheFile(temporary);
        }
    }

    private static void DeleteCacheFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record AssemblyStamp(string Path, long Length, long LastWriteTicks);
    private sealed record AdapterMetadataCache(AdapterManifest Manifest, AssemblyStamp[] Files);
    private sealed record AdapterManifest(string Id, string Entry, string? Name = null, string? Version = null,
        string? Description = null, string? Platform = null);
}
