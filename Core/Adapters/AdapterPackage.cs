namespace ShiroBot.Adapters;

internal sealed record AdapterPackageProbe(
    string Id,
    string EntryAssemblyPath,
    string Type,
    IReadOnlyList<string> SharedAssemblies,
    string Name,
    string Version,
    string? Description,
    string? Platform);

/// <summary>A fresh install can be kept disabled with its startup error available for configuration.</summary>
internal sealed record AdapterInstallResult(InstalledAdapterPackage Package, string? StartError);

internal sealed record InstalledAdapterPackage(
    string Id,
    string AssemblyPath,
    bool Enabled,
    string Name,
    string Version,
    string? Description,
    string? Platform);

/// <param name="Implicit">An older config without [[instances]]: the file root is this instance's config.</param>
internal sealed record InstalledAdapterInstance(
    string Id,
    string PackageId,
    string AssemblyPath,
    string ConfigPath,
    bool Enabled,
    string Name,
    bool PackageEnabled = true,
    bool Implicit = false)
{
    public bool Active => Enabled && PackageEnabled;
}
