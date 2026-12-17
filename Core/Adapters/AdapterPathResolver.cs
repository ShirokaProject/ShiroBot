using ShiroBot.Components.Updates;
using ShiroBot.Configuration;
using ShiroBot.SDK.Abstractions;

namespace ShiroBot.Adapters;

internal static class AdapterPathResolver
{
    public static string[] Resolve(string adapterRoot, CoreConfig coreConfig,
        IReadOnlyList<string>? commandAdapterPaths, AdapterPackageManager packages)
    {
        if (commandAdapterPaths is { Count: > 0 })
        {
            var commandPaths = commandAdapterPaths.Where(File.Exists).Select(Path.GetFullPath).ToArray();
            foreach (var path in commandPaths) BotLog.Info("检测到命令行适配器路径: " + path);
            return commandPaths;
        }

        var configured = coreConfig.Protocols;
        var installed = packages.List();
        var paths = new List<string>();
        foreach (var value in configured.Where(value => !string.IsNullOrWhiteSpace(value)))
        {
            // Accept a DLL name or path, or an installed adapter's id or display name.
            var path = ResolveAdapterPath(adapterRoot, value) ?? installed.FirstOrDefault(package =>
                string.Equals(package.Id, value.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(package.Name, value.Trim(), StringComparison.OrdinalIgnoreCase))?.AssemblyPath;
            // Files left behind by a deletion that could not finish yet are not an adapter to start.
            if (path is not null &&
                StagedComponentUpdates.IsPendingDeletion(adapterRoot, path))
                continue;
            if (path is null)
            {
                // One stale entry must not keep the host (and its Dashboard) from starting.
                BotLog.Error($"未找到配置的 Adapter: {value}，已跳过。请检查核心配置中的 protocols。");
                continue;
            }

            paths.Add(path);
        }

        return
        [
            .. paths.Concat(packages.ListInstances().Where(instance => instance.Active)
                    .Select(instance => instance.AssemblyPath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
    }

    private static string? ResolveAdapterPath(string root, string configured)
    {
        if (File.Exists(configured)) return Path.GetFullPath(configured);
        var name = configured.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? configured[..^4]
            : configured;
        var flat = Path.Combine(root, name + ".dll");
        if (File.Exists(flat)) return flat;
        var folder = Path.Combine(root, name, name + ".dll");
        return File.Exists(folder) ? folder : null;
    }
}
