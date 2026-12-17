using ShiroBot.Adapters;
using ShiroBot.Configuration;
using ShiroBot.Hosting.Runtime;

namespace ShiroBot.Hosting.Commands;

/// <summary>Offline adapter management. These commands run without starting the bot or taking its lock.</summary>
internal static class AdapterManagementCommand
{
    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], "adapter", StringComparison.OrdinalIgnoreCase))
            return false;

        var adapterRoot = GetOptionValue(args, "--adapter-dir") is { Length: > 0 } configuredRoot
            ? Path.GetFullPath(configuredRoot)
            : Path.Combine(HostPaths.Root, "adapters");
        var packages = new AdapterPackageManager(adapterRoot, GetOptionValue(args, "--config"));
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "help";
        try
        {
            switch (action)
            {
                case "list":
                    var installed = packages.ListInstances();
                    foreach (var package in packages.List())
                        Console.WriteLine(
                            $"package={package.Id}\t{package.Version}\t{installed.Count(item => item.PackageId == package.Id)} instances");
                    if (installed.Count == 0)
                    {
                        Console.WriteLine("No adapter instances. Use adapter create <package-id> <unique-id>.");
                        break;
                    }

                    foreach (var adapter in installed)
                        Console.WriteLine(
                            $"{adapter.Id}\tpackage={adapter.PackageId}\t{(adapter.Enabled ? "enabled" : "disabled")}\t{adapter.ConfigPath}");
                    break;
                case "create":
                    var sourceId = GetCommandArgument(args, 2);
                    var instanceId = GetCommandArgument(args, 3);
                    var created = packages.CreateInstance(sourceId, instanceId, GetOptionValue(args, "--name"));
                    Console.WriteLine(
                        $"Created disabled instance {created.Id}; edit {created.ConfigPath}, then enable it.");
                    break;
                case "enable":
                case "disable":
                    var selectedId = GetCommandArgument(args, 2);
                    packages.SetInstanceEnabled(selectedId, action == "enable");
                    Console.WriteLine(
                        $"Instance {selectedId} {(action == "enable" ? "enabled" : "disabled")}; takes effect next start.");
                    break;
                case "config":
                    var selected = packages.GetInstance(GetCommandArgument(args, 2)) ??
                                   throw new InvalidOperationException("Adapter instance not found.");
                    using (ConfigFileLock.Acquire(selected.ConfigPath))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(selected.ConfigPath)!);
                        if (!File.Exists(selected.ConfigPath)) File.WriteAllText(selected.ConfigPath, "");
                    }
                    Console.WriteLine(selected.ConfigPath);
                    break;
                case "remove-package":
                    var removePackageId = GetCommandArgument(args, 2);
                    Console.WriteLine(packages.Uninstall(removePackageId)
                        ? $"Removed adapter package and all its instances: {removePackageId}."
                        : $"Adapter package {removePackageId} is uninstalled; files still in use are removed at the next start.");
                    break;
                case "verify":
                    var verifyPath = GetCommandArgument(args, 2);
                    var verifyRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "adapter_cli",
                        Guid.NewGuid().ToString("N"));
                    try
                    {
                        var probe = packages.Prepare(verifyPath, verifyRoot);
                        Console.WriteLine($"Valid adapter package: {probe.Id}");
                    }
                    finally
                    {
                        if (Directory.Exists(verifyRoot)) Directory.Delete(verifyRoot, true);
                    }

                    break;
                case "install":
                    var packagePath = GetCommandArgument(args, 2);
                    var workRoot = Path.Combine(Path.GetTempPath(), "ShiroBot", "adapter_cli",
                        Guid.NewGuid().ToString("N"));
                    try
                    {
                        var probe = packages.Prepare(packagePath, workRoot);
                        if (packages.Get(probe.Id) is not null &&
                            !args.Contains("--replace", StringComparer.OrdinalIgnoreCase))
                            throw new InvalidOperationException(
                                $"Adapter {probe.Id} is already installed. Pass --replace to replace it.");
                        var enabled = !args.Contains("--no-enable", StringComparer.OrdinalIgnoreCase);
                        var result = packages.Install(probe, enabled);
                        Console.WriteLine(
                            $"Installed package {result.Id} to {result.AssemblyPath}; create an instance with adapter create {result.Id} <unique-id>");
                    }
                    finally
                    {
                        if (Directory.Exists(workRoot)) Directory.Delete(workRoot, true);
                    }

                    break;
                case "remove":
                case "uninstall":
                    var id = GetCommandArgument(args, 2);
                    packages.DeleteInstance(id);
                    Console.WriteLine($"Removed adapter instance {id}.");
                    break;
                default:
                    Console.WriteLine("Adapter management commands:");
                    Console.WriteLine("  ShiroBot adapter list [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter verify <dll|zip> [--adapter-dir <path>]");
                    Console.WriteLine(
                        "  ShiroBot adapter install <dll|zip> [--replace] [--no-enable] [--adapter-dir <path>]");
                    Console.WriteLine(
                        "  ShiroBot adapter create <package-id> <instance-id> [--name <name>] [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter config <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter enable|disable <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter remove <instance-id> [--adapter-dir <path>]");
                    Console.WriteLine("  ShiroBot adapter remove-package <package-id> [--adapter-dir <path>]");
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine("Adapter command failed: " + ex.Message);
            Environment.ExitCode = 1;
        }

        return true;
    }

    private static string GetCommandArgument(string[] args, int index)
    {
        if (args.Length <= index || args[index].StartsWith("--", StringComparison.Ordinal))
            throw new InvalidOperationException("Missing adapter command argument.");
        return args[index];
    }

    private static string? GetOptionValue(string[] args, string option)
    {
        for (var index = 0; index < args.Length - 1; index++)
            if (string.Equals(args[index], option, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        return null;
    }
}
