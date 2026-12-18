using System.Collections;
using System.Text.Json;
using ShiroBot.Configuration;
using Tomlyn;
using Tomlyn.Model;

namespace ShiroBot.Adapters;

internal sealed class PackageAdapterInstance
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public Dictionary<string, object?> Config { get; set; } = new();
}

internal sealed class PackageAdapterConfig
{
    public List<PackageAdapterInstance>? Instances { get; set; }
}

// The package config is authoritative; mutations preserve other instances and unknown connection fields.
internal static class AdapterInstanceStore
{
    private static readonly TomlSerializerOptions Options = new()
        { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static bool IsDeclared(string path)
    {
        return File.Exists(path) && ReadObject(path).ContainsKey("instances");
    }

    private static Dictionary<string, object?> Normalize(Dictionary<string, object?> values)
    {
        return values.ToDictionary(pair => pair.Key, pair => NormalizeValue(pair.Value));
    }

    private static object? NormalizeValue(object? value)
    {
        return value switch
        {
            TomlTable table => table.ToDictionary(pair => pair.Key, pair => NormalizeValue(pair.Value)),
            Dictionary<string, object?> table => Normalize(table),
            TomlTableArray tables => tables.Select(NormalizeValue).ToList(),
            TomlArray array => array.Select(NormalizeValue).ToList(),
            _ => value
        };
    }

    public static Dictionary<string, object?> ReadObject(string path)
    {
        return File.Exists(path) ? ParseObject(File.ReadAllText(path)) : new Dictionary<string, object?>();
    }

    private static Dictionary<string, object?> ParseObject(string text) =>
        Normalize(TomlSerializer.Deserialize<Dictionary<string, object?>>(text) ?? []);

    public static List<PackageAdapterInstance> Read(string path)
    {
        var instances = File.Exists(path)
            ? TomlSerializer.Deserialize<PackageAdapterConfig>(File.ReadAllText(path), Options)?.Instances ?? []
            : [];
        foreach (var instance in instances) instance.Config = Normalize(instance.Config);
        return instances;
    }

    public static void Write(string path, List<PackageAdapterInstance> instances, bool replaceLegacy = false)
    {
        using (ConfigFileLock.Acquire(path))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".writing-" + Guid.NewGuid().ToString("N");
            try
            {
                if (replaceLegacy)
                    File.WriteAllText(temporary,
                        "# Adapter instances: IDs must be unique across all adapter packages.\n");
                else if (File.Exists(path)) File.Copy(path, temporary);
                new ConfigManager(temporary).ReplaceConfigValue(temporary, "instances", instances
                    .Select<PackageAdapterInstance, object>(item =>
                        new Dictionary<string, object?>
                        {
                            ["id"] = item.Id, ["name"] = item.Name, ["enabled"] = item.Enabled, ["config"] = item.Config
                        }).ToList());
                if (!File.Exists(path) || File.ReadAllText(path) != File.ReadAllText(temporary))
                    File.Move(temporary, path, true);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }

    public static void Mutate(string path, Action<List<PackageAdapterInstance>> mutate)
    {
        using (ConfigFileLock.Acquire(path))
        {
            var instances = Read(path);
            mutate(instances);
            Write(path, instances);
        }
    }

    public static void Update(string path, string id, Action<PackageAdapterInstance> update)
    {
        Mutate(path, instances =>
        {
            var item = instances.SingleOrDefault(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase))
                       ?? throw new InvalidOperationException($"未找到适配器实例 {id}。");
            update(item);
        });
    }

    // An undeclared (implicit single-instance) config is the instance's config itself.
    public static Dictionary<string, object?> GetConfig(string path, string id)
    {
        return !IsDeclared(path)
            ? ReadObject(path)
            : Read(path).Single(item => string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)).Config;
    }

    public static T Load<T>(string path, string id) where T : class, new()
    {
        T loaded = new();
        Patch(path, id,
            temporary => loaded = new ConfigManager(temporary).LoadConfig<T>(temporary, "适配器实例") ?? new T());
        return loaded;
    }

    public static void Save<T>(string path, string id, T config) where T : class
    {
        Update(path, id, item =>
        {
            var values =
                TomlSerializer.Deserialize<Dictionary<string, object?>>(TomlSerializer.Serialize(config, Options)) ??
                new Dictionary<string, object?>();
            Merge(item.Config, Normalize(values));
        });
    }

    private static void Merge(Dictionary<string, object?> target, Dictionary<string, object?> source)
    {
        foreach (var (key, value) in source)
            if (value is Dictionary<string, object?> nested &&
                target.GetValueOrDefault(key) is Dictionary<string, object?> existing) Merge(existing, nested);
            else target[key] = value;
    }

    internal static TomlTable ToTomlTable(Dictionary<string, object?> values)
    {
        var table = new TomlTable();
        foreach (var (key, value) in values)
            if (value is not null)
                table[key] = ToTomlValue(value)!;
        return table;
    }

    private static object? ToTomlValue(object? value)
    {
        if (value is Dictionary<string, object?> table) return ToTomlTable(table);
        if (value is string || value is not IEnumerable array)
        {
            return value;
        }

        {
            var result = new TomlArray();
            foreach (var item in array) result.Add(ToTomlValue(item));
            return result;
        }
    }

    public static void Patch(string path, string id, Action<string> patch)
    {
        using (ConfigFileLock.Acquire(path))
        {
            if (!IsDeclared(path))
            {
                patch(path);
                return;
            }

            var temporary = Path.Combine(Path.GetTempPath(),
                "shiro-instance-" + Guid.NewGuid().ToString("N") + ".toml");
            try
            {
                var original = TomlSerializer.Serialize(ToTomlTable(GetConfig(path, id)));
                File.WriteAllText(temporary, original);
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                patch(temporary);
                // A no-op on one instance must not reformat the shared [[instances]] blocks.
                var updated = File.ReadAllText(temporary);
                if (updated == original) return;
                var config = ParseObject(updated);
                Update(path, id, item => item.Config = config);
            }
            finally
            {
                File.Delete(temporary);
            }
        }
    }
}
