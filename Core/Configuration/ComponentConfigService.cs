using System.Text.Json;
using ShiroBot.Adapters;
using ShiroBot.Components.Reloading;
using ShiroBot.Configuration.Schema;
using ShiroBot.Plugins;
using Tomlyn;

namespace ShiroBot.Configuration;

/// <summary>Resolved for one request. A disabled component needs only its file to describe its fields.</summary>
internal sealed class ComponentConfigTarget(string id, string path, bool isAdapter,
    Func<ConfigSchemaItem[]> readSchema, int declaredPriority = 0)
{
    public string Id => id;
    public string Path => path;
    public bool IsAdapter => isAdapter;
    public int DeclaredPriority => declaredPriority;
    public ConfigSchemaItem[] Schema => field ??= readSchema();
    public IReadOnlyDictionary<string, object?> Read() => isAdapter
        ? AdapterInstanceStore.GetConfig(path, id)
        : ComponentConfigFile.Read(path);

    public bool HasConfig => (isAdapter ? Read().Count > 0 : File.Exists(path)) || Schema.Length > 0;

    public string ReadRaw() => isAdapter && AdapterInstanceStore.IsDeclared(path)
        ? TomlSerializer.Serialize(AdapterInstanceStore.ToTomlTable(AdapterInstanceStore.GetConfig(path, id)))
        : File.Exists(path) ? File.ReadAllText(path) : string.Empty;
}

/// <summary>Resolve the component's own TOML, save changes and apply them to its running instance.</summary>
internal sealed class ComponentConfigService(ConfigManager configManager, PluginManager plugins,
    AdapterPackageManager packages, AdapterManager adapters, ComponentReloadCoordinator reloads)
{
    public ComponentConfigTarget? FindPlugin(string id)
    {
        var entry = PluginCatalog.FindEntry(plugins, id);
        if (entry is null) return null;

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plugins.PluginRootPath));
        var directory = Path.GetDirectoryName(Path.GetFullPath(entry.AssemblyPath))!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (directory.Equals(root, comparison)) directory = Path.Combine(root, entry.Id);

        return new ComponentConfigTarget(entry.Id, Path.Combine(directory, "config.toml"), false,
            () => ComponentConfigSchemaReader.Read(entry.AssemblyPath,
                PluginCatalog.FindLoadedPlugin(plugins, entry.Id)?.PluginAssembly), entry.DeclaredPriority);
    }

    public ComponentConfigTarget? FindAdapter(string id)
    {
        var instance = packages.GetInstance(id);
        if (instance is null || packages.Get(instance.PackageId) is not { } package) return null;

        return new ComponentConfigTarget(instance.Id, instance.ConfigPath, true,
            () => ComponentConfigSchemaReader.Read(package.AssemblyPath, adapters.GetLoadedAssembly(instance.Id)));
    }

    public bool IsLoaded(ComponentConfigTarget target) => target.IsAdapter
        ? adapters.LoadedIds.Contains(target.Id, StringComparer.OrdinalIgnoreCase)
        : PluginCatalog.FindLoadedPlugin(plugins, target.Id) is not null;

    public void SavePatch(ComponentConfigTarget target, JsonElement patch)
    {
        void Save(string path) => ComponentConfigFile.ApplyPatch(configManager, path, patch, target.Schema);
        if (target.IsAdapter) AdapterInstanceStore.Patch(target.Path, target.Id, Save);
        else Save(target.Path);
    }

    // Check the draft revision and save under one lock. A mismatch returns the newer text for the editor.
    public static string? SaveRaw(ComponentConfigTarget target, string content, string? revision,
        CancellationToken token)
    {
        using var fileLock = ConfigFileLock.Acquire(target.Path);
        token.ThrowIfCancellationRequested();
        var current = target.ReadRaw();
        if (!string.IsNullOrEmpty(revision) && revision != ComponentConfigFile.GetRevision(current)) return current;
        if (current == content) return null;

        if (target.IsAdapter)
        {
            // Patch gives the writer just the selected instance's table, never the shared file.
            AdapterInstanceStore.Patch(target.Path, target.Id, path => File.WriteAllText(path, content));
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target.Path)!);
            File.WriteAllText(target.Path, content);
        }

        return null;
    }

    public async Task<string> ApplyAsync(ComponentConfigTarget target)
    {
        var applied = target.IsAdapter
            ? await reloads.ExecuteAdapterMutationAsync(() => adapters.ApplyConfigByIdAsync(target.Id)).ConfigureAwait(false)
            : await plugins.ApplyConfigByIdAsync(target.Id).ConfigureAwait(false);
        return applied ? "applied" : IsLoaded(target) ? "legacy_saved_only" : "pending_start";
    }
}
