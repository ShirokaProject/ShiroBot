using System.Collections.Concurrent;
using ShiroBot.Components.Updates;
using ShiroBot.Hosting.Runtime;

namespace ShiroBot.Plugins.Loading;

/// <summary>Finds installed entry points and resolves their aliases using metadata only.</summary>
internal sealed class PluginDiscovery
{
    private readonly ConcurrentDictionary<string, ProbeCacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    public PluginProbeInfo? Read(string assemblyPath)
    {
        var fullPath = Path.GetFullPath(assemblyPath);
        var file = new FileInfo(fullPath);
        if (!file.Exists)
        {
            Invalidate(fullPath);
            return null;
        }

        if (_cache.TryGetValue(fullPath, out var cached) &&
            cached.Length == file.Length && cached.LastWriteTimeUtc == file.LastWriteTimeUtc)
            return cached.Info;

        var info = PluginMetadataReader.TryRead(fullPath);
        _cache[fullPath] = new ProbeCacheEntry(file.Length, file.LastWriteTimeUtc, info);
        return info;
    }

    public void Invalidate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        // Disabled files are probed too. Invalidate the exact entry as well as any directory children.
        _cache.TryRemove(fullPath, out _);
        if (fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            fullPath.EndsWith(".dll.disable", StringComparison.OrdinalIgnoreCase)) return;
        var prefix = Path.TrimEndingDirectorySeparator(fullPath) + Path.DirectorySeparatorChar;
        foreach (var key in _cache.Keys)
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                _cache.TryRemove(key, out _);
    }

    public static IEnumerable<string> EnumerateEntries(string pluginRoot, bool probeMetadata = true)
    {
        var yieldedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        var rootLevelDlls = Directory.EnumerateFiles(pluginRoot, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(dll => !IsSdk(dll) && !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, dll))
            .OrderBy(dll => dll, StringComparer.OrdinalIgnoreCase);

        foreach (var path in rootLevelDlls.Select(Path.GetFullPath).Where(yieldedPaths.Add))
            yield return path;

        var directories = Directory.EnumerateDirectories(pluginRoot)
            .Where(directory => !Path.GetFileName(directory).Equals(StagedComponentUpdates.DirectoryName,
                                    StringComparison.OrdinalIgnoreCase) &&
                                !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, directory))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase);
        foreach (var directory in directories)
        foreach (var dll in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
                     .Where(path => !IsSdk(path)).OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            var path = Path.GetFullPath(dll);
            if ((!probeMetadata || PluginMetadataReader.TryRead(path) is not null) && yieldedPaths.Add(path))
                yield return path;
        }

        static bool IsSdk(string path) =>
            Path.GetFileName(path).Equals("ShiroBot.SDK.dll", StringComparison.OrdinalIgnoreCase);
    }

    public List<string> GetCandidates(string pluginRoot, bool includePluginNames)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in EnumerateEntries(pluginRoot, probeMetadata: false))
        {
            var info = Read(path);
            if (info is null || !seenIds.Add(info.Id)) continue;
            var parent = Path.GetDirectoryName(path);
            if (string.IsNullOrWhiteSpace(parent)) continue;

            var normalizedParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
            var candidate = normalizedParent.Equals(pluginRoot, StringComparison.OrdinalIgnoreCase)
                ? Path.GetFileNameWithoutExtension(path)
                : new DirectoryInfo(normalizedParent).Name;
            var relative = Path.GetRelativePath(pluginRoot, path).Replace(Path.DirectorySeparatorChar, '/');
            if (!string.IsNullOrWhiteSpace(relative) && !relative.StartsWith("..", StringComparison.Ordinal))
                candidates.Add(relative);
            if (!string.IsNullOrWhiteSpace(candidate)) candidates.Add(candidate);
            if (includePluginNames) candidates.Add(info.Id);
        }

        return [.. candidates.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)];
    }

    public IReadOnlyList<string> Resolve(string pluginRoot, string nameOrPath)
    {
        var candidates = ResolveCore(pluginRoot, nameOrPath);
        if (candidates.Count == 0) return candidates;
        // All forms of a name obey pending deletion, including explicit absolute DLL paths.
        var pendingDeletion = StagedComponentUpdates.GetStagedDeletionTargets(pluginRoot);
        return pendingDeletion.Count == 0
            ? candidates
            : [.. candidates.Where(path => !StagedComponentUpdates.IsPendingDeletion(pendingDeletion, path))];
    }

    private IReadOnlyList<string> ResolveCore(string pluginRoot, string nameOrPath)
    {
        var input = nameOrPath.Trim();
        if (Path.GetExtension(input).Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
            input.Contains(Path.DirectorySeparatorChar) || input.Contains(Path.AltDirectorySeparatorChar))
        {
            var fullPath = Path.GetFullPath(Path.IsPathRooted(input) ? input : Path.Combine(HostPaths.Root, input));
            if (File.Exists(fullPath)) return [fullPath];
            if (Directory.Exists(fullPath)) return ResolveDirectory(fullPath, input);
            if (Path.IsPathRooted(input)) return [];

            var relativePath = Path.GetFullPath(Path.Combine(pluginRoot, input));
            if (File.Exists(relativePath)) return [relativePath];
            return Directory.Exists(relativePath) ? ResolveDirectory(relativePath, input) : [];
        }

        foreach (var alias in Aliases(input))
        {
            var directDll = Path.Combine(pluginRoot, $"{alias}.dll");
            if (File.Exists(directDll)) return [Path.GetFullPath(directDll)];
            var directoryDll = Path.Combine(pluginRoot, alias, $"{alias}.dll");
            if (File.Exists(directoryDll)) return [Path.GetFullPath(directoryDll)];
            var directory = Path.Combine(pluginRoot, alias);
            if (!Directory.Exists(directory)) continue;
            var candidates = ResolveDirectory(directory, input);
            if (candidates.Count > 0) return candidates;
        }

        var aliases = Aliases(input).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return
        [
            .. EnumerateEntries(pluginRoot, probeMetadata: false).Where(path =>
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                var directoryName = new DirectoryInfo(Path.GetDirectoryName(path) ?? pluginRoot).Name;
                return Matches(fileName, aliases) ||
                       (Matches(directoryName, aliases) &&
                        fileName.Equals(directoryName, StringComparison.OrdinalIgnoreCase)) ||
                       Matches(Read(path)?.Id, aliases);
            }).Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    private IReadOnlyList<string> ResolveDirectory(string directory, string nameOrPath)
    {
        var directoryName = new DirectoryInfo(directory).Name;
        var inputName = Path.GetFileName(nameOrPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var aliases = Aliases(inputName).Concat(Aliases(directoryName)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sameNameDll = Path.Combine(directory, $"{directoryName}.dll");
        if (File.Exists(sameNameDll)) return [Path.GetFullPath(sameNameDll)];

        var files = Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var matching = files.Where(path => Matches(Path.GetFileNameWithoutExtension(path), aliases) ||
                                           Matches(Read(path)?.Id, aliases))
            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (matching.Count > 0) return matching;
        var loadable = files.Where(path => Read(path) is not null).Select(Path.GetFullPath).ToList();
        return loadable.Count == 1 ? loadable : [];
    }

    private static IEnumerable<string> Aliases(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;
        yield return name;
        const string prefix = "ShiroBot.";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && name.Length > prefix.Length)
            yield return name[prefix.Length..];
    }

    private static bool Matches(string? name, HashSet<string> aliases) =>
        !string.IsNullOrWhiteSpace(name) && Aliases(name).Any(aliases.Contains);

    private sealed record ProbeCacheEntry(long Length, DateTime LastWriteTimeUtc, PluginProbeInfo? Info);
}
