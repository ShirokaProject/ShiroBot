using System.Text.Json;
using ShiroBot.Configuration;
using Tomlyn;

namespace ShiroBot.Adapters;

/// <summary>Owns package switches and instance definitions; it never loads or replaces assemblies.</summary>
internal sealed class AdapterInstanceRegistry(string root, string coreConfigPath, AdapterPackageCatalog packages)
{
    public IReadOnlyList<InstalledAdapterInstance> List()
    {
        var result = new List<InstalledAdapterInstance>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages.List())
        {
            var path = ConfigPath(package);
            var enabled = IsPackageEnabled(package.Id);
            if (!AdapterInstanceStore.IsDeclared(path))
            {
                AddId(package.Id);
                result.Add(new InstalledAdapterInstance(package.Id, package.Id, package.AssemblyPath, path,
                    ReadImplicitEnabled(path), package.Name, enabled, true));
                continue;
            }

            foreach (var item in AdapterInstanceStore.Read(path))
            {
                ValidateInstanceId(item.Id);
                AddId(item.Id);
                result.Add(new InstalledAdapterInstance(item.Id, package.Id, package.AssemblyPath, path, item.Enabled,
                    string.IsNullOrWhiteSpace(item.Name) ? item.Id : item.Name, enabled));
            }
        }

        return [.. result.OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase)];

        void AddId(string id)
        {
            if (!ids.Add(id)) throw new InvalidOperationException($"适配器实例 ID {id} 重复，请使用全局唯一 ID。");
        }
    }

    public InstalledAdapterInstance? Get(string id) =>
        List().FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public InstalledAdapterInstance Create(string packageId, string id, string? name)
    {
        ValidateInstanceId(id);
        ValidateName(name);
        var package = FindPackage(packageId);
        if (Get(id) is not null) throw new InvalidOperationException($"适配器实例 ID {id} 已存在。");
        Materialize(package);
        AdapterInstanceStore.Mutate(ConfigPath(package), instances => instances.Add(new PackageAdapterInstance
            { Id = id, Name = string.IsNullOrWhiteSpace(name) ? id : name.Trim() }));
        return Get(id)!;
    }

    public bool Materialize(InstalledAdapterPackage package)
    {
        var path = ConfigPath(package);
        using var fileLock = ConfigFileLock.Acquire(path);
        if (AdapterInstanceStore.IsDeclared(path)) return false;
        if (File.Exists(path) && !File.Exists(path + ".pre-instances.bak"))
            File.Copy(path, path + ".pre-instances.bak", false);
        AdapterInstanceStore.Write(path, [new PackageAdapterInstance
        {
            Id = package.Id, Name = package.Name, Enabled = ReadImplicitEnabled(path),
            Config = AdapterInstanceStore.ReadObject(path)
        }], true);
        return true;
    }

    public InstalledAdapterInstance Update(string id, string newId, string? name)
    {
        var instance = Get(id) ?? throw new InvalidOperationException($"未安装 Adapter 实例: {id}");
        newId = newId.Trim();
        ValidateInstanceId(newId);
        ValidateName(name);
        if (!newId.Equals(instance.Id, StringComparison.OrdinalIgnoreCase) && Get(newId) is not null)
            throw new InvalidOperationException($"适配器实例 ID {newId} 已存在。");
        if (instance.Implicit) Materialize(FindPackage(instance.PackageId));
        AdapterInstanceStore.Update(instance.ConfigPath, instance.Id, item =>
        {
            item.Id = newId;
            if (name is not null) item.Name = string.IsNullOrWhiteSpace(name) ? newId : name.Trim();
        });
        return Get(newId)!;
    }

    public void SetEnabled(string id, bool enabled)
    {
        var instance = Get(id) ?? throw new InvalidOperationException($"未安装 Adapter 实例: {id}");
        if (instance.Implicit)
            new ConfigManager(instance.ConfigPath).SetConfigValue(instance.ConfigPath, "enabled", enabled);
        else AdapterInstanceStore.Update(instance.ConfigPath, id, item => item.Enabled = enabled);
    }

    public void EnablePackageForInstance(InstalledAdapterInstance instance)
    {
        foreach (var other in List().Where(item =>
                     item.PackageId.Equals(instance.PackageId, StringComparison.OrdinalIgnoreCase) &&
                     !item.Id.Equals(instance.Id, StringComparison.OrdinalIgnoreCase) && item.Enabled))
            SetEnabled(other.Id, false);
        SetPackageEnabled(instance.PackageId, true);
    }

    public void Delete(string id)
    {
        var instance = Get(id);
        if (instance is null) return;
        if (instance.Implicit) Materialize(FindPackage(instance.PackageId));
        AdapterInstanceStore.Mutate(instance.ConfigPath,
            instances => instances.RemoveAll(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
    }

    public bool IsPackageEnabled(string id) =>
        ReadProtocols().Any(value => value.Trim().Equals(id, StringComparison.OrdinalIgnoreCase));

    public void SetPackageEnabled(string id, bool enabled)
    {
        var package = FindPackage(id);
        using var fileLock = ConfigFileLock.Acquire(coreConfigPath);
        var protocols = ReadProtocols().Where(value =>
            !value.Trim().Equals(package.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (enabled) protocols.Add(package.Id);
        new ConfigManager(coreConfigPath).SetConfigValue(coreConfigPath, "protocols", protocols.ToArray());
    }

    // Removal must also work when the installed DLL can no longer be read.
    public void DisablePackage(string id)
    {
        using var fileLock = ConfigFileLock.Acquire(coreConfigPath);
        var current = ReadProtocols();
        var protocols = current.Where(value => !value.Trim().Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (protocols.Length != current.Length)
            new ConfigManager(coreConfigPath).SetConfigValue(coreConfigPath, "protocols", protocols);
    }

    public void EnsureConfig(InstalledAdapterPackage package)
    {
        var path = ConfigPath(package);
        using var fileLock = ConfigFileLock.Acquire(path);
        if (!AdapterInstanceStore.IsDeclared(path)) AdapterInstanceStore.Write(path, [], true);
    }

    private InstalledAdapterPackage FindPackage(string id) =>
        packages.List().FirstOrDefault(item => item.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"未安装 Adapter 包: {id}");

    private string ConfigPath(InstalledAdapterPackage package) => Path.Combine(root, package.Id, "config.toml");

    private string[] ReadProtocols() => File.Exists(coreConfigPath)
        ? TomlSerializer.Deserialize<ProtocolConfig>(File.ReadAllText(coreConfigPath),
            new TomlSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })?.Protocols ?? []
        : [];

    private static bool ReadImplicitEnabled(string path) =>
        AdapterInstanceStore.ReadObject(path).GetValueOrDefault("enabled") is true;

    private static void ValidateName(string? name)
    {
        if (name?.Length > 100) throw new InvalidOperationException("实例显示名称最多 100 个字符。");
    }

    private static void ValidateInstanceId(string id)
    {
        AdapterPackageFiles.ValidateId(id);
        if (id.Length > 64 || id.Any(character =>
                !char.IsAsciiLetterOrDigit(character) && character is not '.' and not '-' and not '_'))
            throw new InvalidOperationException("实例 ID 最多 64 个字符，只能使用英文字母、数字、点、横线和下划线。");
    }

    private sealed class ProtocolConfig
    {
        public string[] Protocols { get; set; } = [];
    }
}
