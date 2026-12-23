using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace ShiroBot.Plugins.Loading;

/// <summary>Plugin-owned assets live in the load shadow, never in the shared NuGet cache.</summary>
internal static partial class PluginNativeBundle
{
    internal const string FileName = "native.zip";
    private const long MaxBytes = 100L * 1024 * 1024;

    internal static bool IsArchive(string name) => name.Equals(FileName, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[-a-zA-Z0-9_+.]+\.(dll|dylib|so(\.\d+)*)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    internal static partial Regex LibraryName();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.-]*\z")]
    private static partial Regex RidName();

    private static IEnumerable<string> Libraries(string ridDirectory)
    {
        var path = Path.Combine(ridDirectory, "native");
        return Directory.Exists(path)
            ? Directory.EnumerateFiles(path).Where(file => LibraryName().IsMatch(Path.GetFileName(file)))
            : [];
    }

    internal static void Validate(string root, string? attachment) => Read(root, null, attachment);

    // Preview checks the same archive and RID rules without extracting files.
    internal static IReadOnlyList<string> Read(string root, string? shadow, string? attachment = null)
    {
        var candidates = PluginRuntimeDependencyManager.EnumerateRidCandidates(RuntimeInformation.RuntimeIdentifier).ToArray();
        var files = new List<string>();
        var runtimes = Path.Combine(shadow ?? root, "runtimes");
        if (Directory.Exists(runtimes))
        {
            foreach (var rid in candidates)
            {
                files.AddRange(Libraries(Path.Combine(runtimes, rid)));
                if (files.Count > 0) break;
            }
            if (files.Count == 0 && Directory.EnumerateDirectories(runtimes).Any(dir => Libraries(dir).Any()))
                throw new InvalidOperationException($"插件自带的原生库不支持 {candidates[0]}。");
        }

        var archives = Directory.EnumerateFiles(root).Where(path => IsArchive(Path.GetFileName(path))).ToArray();
        if (attachment is not null) archives = [.. archives, attachment];
        if (archives.Length == 0) return files;
        if (archives.Length != 1 || new FileInfo(archives[0]).Length > MaxBytes)
            throw new InvalidOperationException("插件只允许一个不超过 100 MiB 的 native.zip。");

        try
        {
            using var archive = ZipFile.OpenRead(archives[0]);
            if (archive.Entries.Count > 1000) throw new InvalidOperationException("native.zip 文件数量超过限制。");
            var assets = new Dictionary<string, Dictionary<string, ZipArchiveEntry>>(StringComparer.OrdinalIgnoreCase);
            long remaining = MaxBytes;
            foreach (var entry in archive.Entries)
            {
                var parts = entry.FullName.Split('/');
                if (entry.Length > remaining || entry.FullName.StartsWith('/') ||
                    parts.Any(part => part is "." or ".." || part.Contains('\\') || part.Contains(':')))
                    throw new InvalidOperationException("native.zip 包含非法路径或解压后超过 100 MiB。");
                remaining -= entry.Length;
                if (entry.Name.Length == 0) continue;
                var rid = parts switch
                {
                    [var id, _] => id,
                    ["runtimes", var id, "native", _] => id,
                    _ => throw new InvalidOperationException("native.zip 中的原生库必须按 RID 分目录。")
                };
                if (!RidName().IsMatch(rid) || !LibraryName().IsMatch(entry.Name))
                    throw new InvalidOperationException($"native.zip 原生库路径无效: {entry.FullName}");
                if (!assets.TryGetValue(rid, out var group))
                    assets[rid] = group = new(StringComparer.OrdinalIgnoreCase);
                if (!group.TryAdd(entry.Name, entry))
                    throw new InvalidOperationException($"native.zip 中存在同名原生库: {entry.FullName}");
            }

            var selected = candidates.FirstOrDefault(assets.ContainsKey)
                           ?? throw new InvalidOperationException($"native.zip 不支持 {candidates[0]}，包含: {string.Join(", ", assets.Keys)}");
            var directory = shadow is null ? null : Directory.CreateDirectory(Path.Combine(shadow, ".native")).FullName;
            foreach (var (name, entry) in assets[selected])
            {
                if (files.Any(path => name.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"native.zip 与插件包内的原生库重名: {name}");
                if (directory is null) continue;
                // Only use validated basenames. Never extract archive paths into the plugin or cache.
                var destination = Path.Combine(directory, name);
                entry.ExtractToFile(destination);
                files.Add(destination);
            }
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException("无法读取插件的 native.zip。", ex);
        }
        return files;
    }
}
