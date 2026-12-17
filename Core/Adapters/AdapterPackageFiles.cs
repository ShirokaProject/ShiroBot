using System.IO.Compression;
using ShiroBot.Adapters.Compatibility;
using ShiroBot.Components.Updates;

namespace ShiroBot.Adapters;

/// <summary>Validates archives and copies package-owned files while preserving user configuration and data.</summary>
internal static class AdapterPackageFiles
{
    private const long MaxPackageBytes = 100L * 1024L * 1024L;
    private const long MaxExtractedBytes = 500L * 1024L * 1024L;
    private const int MaxArchiveEntries = 4096;

    public static AdapterPackageProbe Prepare(string packagePath, string workRoot)
    {
        var path = Path.GetFullPath(packagePath);
        if (!File.Exists(path)) throw new FileNotFoundException("Adapter 包不存在。", path);
        if (new FileInfo(path).Length > MaxPackageBytes) throw new InvalidOperationException("Adapter 包不能超过 100MB。");
        var extension = Path.GetExtension(path);
        string entry;
        if (extension.Equals(".dll", StringComparison.OrdinalIgnoreCase)) entry = path;
        else if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var extractRoot = Path.Combine(workRoot, "extract");
            Directory.CreateDirectory(extractRoot);
            ExtractZip(path, extractRoot);
            var entries = Directory.EnumerateFiles(extractRoot, "*.dll", SearchOption.AllDirectories)
                .Where(dll => AdapterContractProbe.ReadMetadata(dll) is not null).ToArray();
            entry = entries.Length switch
            {
                1 => entries[0],
                0 => throw new InvalidOperationException("压缩包中未找到有效 Adapter DLL。"),
                _ => throw new InvalidOperationException("压缩包中包含多个 BotAdapter 入口。")
            };
        }
        else throw new InvalidOperationException("只支持 .dll 或 .zip Adapter 包。");

        var metadata = AdapterContractProbe.ReadMetadata(entry)
                       ?? throw new InvalidOperationException("未找到有效的 BotAdapter 入口。");
        ValidateId(metadata.Id);
        return new AdapterPackageProbe(metadata.Id, entry, extension.TrimStart('.').ToLowerInvariant(),
            metadata.SharedAssemblies, metadata.Name ?? metadata.Id, metadata.Version ?? "1.0.0",
            metadata.Description, metadata.Protocol);
    }

    public static string EntryRelativePath(AdapterPackageProbe package) => package.Type == "dll"
        ? Path.GetFileName(package.EntryAssemblyPath)
        : Path.GetRelativePath(FindExtractRoot(package.EntryAssemblyPath), package.EntryAssemblyPath);

    public static void Copy(AdapterPackageProbe package, string target)
    {
        var files = new List<string>();
        if (package.Type == "dll")
        {
            Directory.CreateDirectory(target);
            var name = Path.GetFileName(package.EntryAssemblyPath);
            File.Copy(package.EntryAssemblyPath, Path.Combine(target, name));
            files.Add(name);
        }
        else
        {
            var sourceRoot = FindExtractRoot(package.EntryAssemblyPath);
            foreach (var source in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(sourceRoot, source);
                if (relative == StagedComponentUpdates.PackageFilesName ||
                    relative.Equals("adapter.json", StringComparison.OrdinalIgnoreCase)) continue;
                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(source, destination);
                files.Add(relative);
            }
        }

        File.WriteAllLines(Path.Combine(target, StagedComponentUpdates.PackageFilesName), files);
    }

    public static void PreserveUserFiles(string target, string staging)
    {
        if (!Directory.Exists(target)) return;
        var manifest = Path.Combine(target, StagedComponentUpdates.PackageFilesName);
        var oldPackageFiles = File.Exists(manifest)
            ? File.ReadAllLines(manifest).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(target, source);
            if (relative.Equals("adapter.json", StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(StagedComponentUpdates.PackageFilesName, StringComparison.OrdinalIgnoreCase)) continue;
            var isConfig = Path.GetFileName(source).Equals("config.toml", StringComparison.OrdinalIgnoreCase);
            if (!isConfig && oldPackageFiles.Contains(relative)) continue;
            var destination = Path.Combine(staging, relative);
            if (!isConfig && File.Exists(destination)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, isConfig);
        }
    }

    public static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.StartsWith('.') || id is "." or ".." || id != id.Trim() ||
            id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..", StringComparison.Ordinal) ||
            id.Contains('/') || id.Contains('\\') ||
            string.Equals(id, "CON", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "PRN", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "AUX", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "NUL", StringComparison.OrdinalIgnoreCase) ||
            (id.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && id.Length == 4 && char.IsDigit(id[3])) ||
            (id.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && id.Length == 4 && char.IsDigit(id[3])))
            throw new InvalidOperationException("Adapter ID 包含非法路径字符。");
    }

    public static bool IsStrictChild(string root, string path) =>
        IsUnder(root, path) && !Path.GetFullPath(root).Equals(Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ExtractZip(string path, string destinationRoot)
    {
        var root = Path.GetFullPath(destinationRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count > MaxArchiveEntries) throw new InvalidOperationException("压缩包文件数量超过限制。");
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > MaxExtractedBytes - total) throw new InvalidOperationException("压缩包解压后大小超过限制。");
            total += entry.Length;
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!IsUnder(root, destination)) throw new InvalidOperationException("压缩包包含非法路径。");
            if (string.IsNullOrEmpty(entry.Name)) Directory.CreateDirectory(destination);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, true);
            }
        }
    }

    private static bool IsUnder(string root, string path) => path.StartsWith(
        Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
        Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static string FindExtractRoot(string entryPath)
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(entryPath)!);
        while (current.Parent is not null && !current.Name.Equals("extract", StringComparison.OrdinalIgnoreCase))
            current = current.Parent;
        return current.FullName;
    }
}
