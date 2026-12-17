using ShiroBot.Components.Updates;
using ShiroBot.Plugins.Loading;
using static ShiroBot.Adapters.AdapterPackageFiles;

namespace ShiroBot.Adapters;

/// <summary>Coordinates installed packages, replacement rollback and staged updates.</summary>
internal sealed class AdapterPackageManager
{
    private readonly string _root;
    private readonly AdapterPackageCatalog _catalog;
    private readonly AdapterInstanceRegistry _instances;

    public AdapterPackageManager(string adapterRoot, string? coreConfigPath = null)
    {
        _root = Path.GetFullPath(adapterRoot);
        _catalog = new AdapterPackageCatalog(_root);
        _instances = new AdapterInstanceRegistry(_root,
            coreConfigPath is null ? Path.Combine(Path.GetDirectoryName(_root)!, "config.toml")
                : Path.GetFullPath(coreConfigPath), _catalog);
    }

    public IReadOnlyList<InstalledAdapterPackage> List() =>
        [.. _catalog.List().Select(WithEnabled)];

    public InstalledAdapterPackage? Get(string id) =>
        List().FirstOrDefault(package => package.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    // Retained for startup callers; current package configs are the only instance registry.
    public void InitializeInstances() => _ = _instances.List();

    public IReadOnlyList<InstalledAdapterInstance> ListInstances() => _instances.List();

    public InstalledAdapterInstance? GetInstance(string id) => _instances.Get(id);

    public InstalledAdapterInstance CreateInstance(string packageId, string id, string? name) =>
        _instances.Create(packageId, id, name);

    public bool Materialize(InstalledAdapterPackage package) => _instances.Materialize(package);

    public InstalledAdapterInstance UpdateInstance(string id, string newId, string? name) =>
        _instances.Update(id, newId, name);

    public void SetInstanceEnabled(string id, bool enabled) => _instances.SetEnabled(id, enabled);

    public void EnablePackageForInstance(InstalledAdapterInstance instance) => _instances.EnablePackageForInstance(instance);

    public void DeleteInstance(string id) => _instances.Delete(id);

    public bool IsPackageEnabled(InstalledAdapterPackage package) => _instances.IsPackageEnabled(package.Id);

    public void SetPackageEnabled(string id, bool enabled) => _instances.SetPackageEnabled(id, enabled);

    public void SetEnabled(string id, bool enabled) => SetPackageEnabled(id, enabled);

    public AdapterPackageProbe Prepare(string packagePath, string workRoot) =>
        AdapterPackageFiles.Prepare(packagePath, workRoot);

    public InstalledAdapterPackage Install(AdapterPackageProbe package, bool enabled)
    {
        EnsureNotPendingDeletion(package.Id);
        if (Get(package.Id) is not null) InitializeInstances();
        Directory.CreateDirectory(_root);
        var target = GetAdapterDirectory(package.Id);
        var fresh = !Directory.Exists(target);
        var staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        var backup = target + ".backup-" + Guid.NewGuid().ToString("N");
        try
        {
            Copy(package, staging);
            PreserveUserFiles(target, staging);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            try
            {
                Directory.Move(staging, target);
            }
            catch
            {
                if (Directory.Exists(backup)) Directory.Move(backup, target);
                throw;
            }

            TryDeleteDirectory(backup);
            DiscardSupersededUpdate(package.Id);
            var installed = Describe(package, target, enabled);
            if (fresh) _instances.EnsureConfig(installed);
            SetPackageEnabled(package.Id, enabled);
            return installed;
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    /// <summary>
    /// Replacements that fail to start restore the previous package. A failed fresh install stays disabled
    /// so its connection settings can be configured before starting it again.
    /// </summary>
    public async Task<AdapterInstallResult> InstallAndActivateAsync(AdapterPackageProbe package, bool enabled,
        Func<InstalledAdapterPackage, Task> activate, Func<InstalledAdapterPackage, Task>? restore = null,
        bool activateWhenDisabled = false)
    {
        EnsureNotPendingDeletion(package.Id);
        if (Get(package.Id) is not null) InitializeInstances();
        Directory.CreateDirectory(_root);
        var target = GetAdapterDirectory(package.Id);
        var staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        var backup = target + ".backup-" + Guid.NewGuid().ToString("N");
        var previousEnabled = _instances.IsPackageEnabled(package.Id);
        try
        {
            var previous = ReadInstalled(target);
            Copy(package, staging);
            PreserveUserFiles(target, staging);
            if (Directory.Exists(target)) Directory.Move(target, backup);
            Directory.Move(staging, target);
            var installed = Describe(package, target, enabled);
            if (previous is null) _instances.EnsureConfig(installed);
            try
            {
                SetPackageEnabled(package.Id, enabled);
                if (enabled || activateWhenDisabled) await activate(installed).ConfigureAwait(false);
                TryDeleteDirectory(backup);
                DiscardSupersededUpdate(package.Id);
                return new AdapterInstallResult(installed, null);
            }
            catch (Exception activationError) when (previous is null)
            {
                SetEnabled(package.Id, false);
                return new AdapterInstallResult(installed with { Enabled = false }, activationError.Message);
            }
            catch (Exception activationError)
            {
                TryDeleteDirectory(target);
                if (Directory.Exists(backup)) Directory.Move(backup, target);
                SetPackageEnabled(package.Id, previousEnabled);
                if (previous is not null && restore is not null && ReadInstalled(target) is { } restored)
                {
                    try
                    {
                        await restore(restored).ConfigureAwait(false);
                    }
                    catch (Exception rollbackError)
                    {
                        throw new InvalidOperationException(
                            $"新 Adapter 启动失败，旧版本恢复也失败。启动错误: {activationError.Message}; 恢复错误: {rollbackError.Message}",
                            new AggregateException(activationError, rollbackError));
                    }
                }

                if (activationError is SharedAssemblyRestartRequiredException)
                    throw new ComponentUnloadPendingException(
                        $"Adapter {package.Id} 的共享程序集已更新，需要重启宿主后才能替换；已恢复旧版本继续运行。");
                throw new InvalidOperationException($"Adapter 启动失败，已恢复旧版本: {activationError.Message}", activationError);
            }
        }
        finally
        {
            TryDeleteDirectory(staging);
            if (!Directory.Exists(target) && Directory.Exists(backup)) Directory.Move(backup, target);
        }
    }

    public void StageUpdate(AdapterPackageProbe package, bool enabled)
    {
        ValidateId(package.Id);
        EnsureNotPendingDeletion(package.Id);
        var staging = StagedComponentUpdates.GetStagingDirectory(_root, package.Id);
        TryDeleteDirectory(staging);
        Copy(package, staging);
        StagedComponentUpdates.WriteTarget(staging, GetAdapterDirectory(package.Id));
    }

    public bool HasStagedUpdate(string id) => StagedComponentUpdates.HasStaged(_root, id);

    public (IReadOnlyList<string> Applied, IReadOnlyList<(string Id, string Error)> Failed) ApplyStagedUpdates() =>
        StagedComponentUpdates.ApplyStaged(_root);

    /// <summary>Hide packages immediately; retry removal at startup when their files remain in use.</summary>
    public bool Uninstall(string id)
    {
        var path = GetAdapterDirectory(id);
        if (!IsStrictChild(_root, path)) throw new InvalidOperationException("拒绝删除 Adapter 根目录之外的路径。");
        StagedComponentUpdates.DiscardStaged(_root, id);
        _instances.DisablePackage(id);
        _catalog.Invalidate(path);
        if (!Directory.Exists(path)) return true;
        try
        {
            Directory.Delete(path, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StagedComponentUpdates.StageDeletion(_root, id, path, true);
            return false;
        }
    }

    public bool HasPackageFiles(string id) => Directory.Exists(GetAdapterDirectory(id));

    public bool HasStagedDeletion(string id) => StagedComponentUpdates.HasStagedDeletion(_root, id);

    public (IReadOnlyList<string> Applied, IReadOnlyList<(string Id, string Error)> Failed) ApplyStagedDeletions() =>
        StagedComponentUpdates.ApplyStagedDeletions(_root);

    private void EnsureNotPendingDeletion(string id)
    {
        if (HasStagedDeletion(id))
            throw new InvalidOperationException($"适配器 {id} 已登记删除任务，请先重启宿主完成删除，再重新安装。");
    }

    private void DiscardSupersededUpdate(string id)
    {
        try
        {
            StagedComponentUpdates.DiscardStaged(_root, id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string GetAdapterDirectory(string id)
    {
        ValidateId(id);
        return Path.Combine(_root, id);
    }

    private InstalledAdapterPackage WithEnabled(InstalledAdapterPackage package) =>
        package with { Enabled = _instances.IsPackageEnabled(package.Id) };

    private InstalledAdapterPackage? ReadInstalled(string directory) =>
        _catalog.Read(directory) is { } package ? WithEnabled(package) : null;

    private static InstalledAdapterPackage Describe(AdapterPackageProbe package, string target, bool enabled) =>
        new(package.Id, Path.Combine(target, EntryRelativePath(package)), enabled,
            package.Name, package.Version, package.Description, package.Platform);
}
