using System.Globalization;
using System.Text;
using ShiroBot.Hosting.Migration;
using ShiroBot.Hosting.Runtime;
using ShiroBot.Hosting.Startup;
using ShiroBot.Plugins;
using CH = ShiroBot.Terminal.ConsoleOutput;

namespace ShiroBot.Hosting.Commands;

/// <summary>Offline CLI commands: <c>ShiroBot export</c> and <c>ShiroBot import</c>.</summary>
internal static class DataMigrationCommand
{
    public static bool TryRun(string[] args)
    {
        if (args.Length == 0) return false;

        var command = args[0].ToLowerInvariant();
        if (command is not ("export" or "import")) return false;

        try
        {
            if (command == "export") RunOfflineExport(args[1..]);
            else RunOfflineImport(args[1..]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or FileNotFoundException)
        {
            Console.Error.WriteLine($"{command} 失败: {ex.Message}");
            Environment.ExitCode = 1;
        }

        return true;
    }

    private static void RunOfflineExport(string[] args)
    {
        if (HasHelpFlag(args))
        {
            PrintOfflineExportUsage();
            return;
        }

        var parsed = ParseExportArguments(args, allowPathOverrides: true);
        var paths = DataMigrationPaths.Resolve(
            HostPaths.Root,
            parsed.ConfigPath,
            parsed.AdapterDirectory,
            parsed.PluginDirectory);

        var outputPath = ResolveOutputPath(HostPaths.Root, parsed.OutputPath);
        var result = DataMigrationService.ExportToFile(paths, outputPath, parsed.Options);
        Console.WriteLine(FormatExportResult(result));
    }

    private static void RunOfflineImport(string[] args)
    {
        if (HasHelpFlag(args) || args.Length == 0)
        {
            PrintOfflineImportUsage();
            if (args.Length == 0) Environment.ExitCode = 1;
            return;
        }

        var parsed = ParseImportArguments(args, allowPathOverrides: true, allowDryRun: true, allowNoRestart: false);
        if (string.IsNullOrWhiteSpace(parsed.ArchivePath))
        {
            PrintOfflineImportUsage();
            Environment.ExitCode = 1;
            return;
        }

        var inspection = DataMigrationService.InspectArchive(parsed.ArchivePath);
        Console.WriteLine(FormatInspectionSummary(inspection, parsed.ArchivePath));

        if (parsed.DryRun)
        {
            Console.WriteLine("演练模式（--dry-run）：未修改任何本地文件。");
            return;
        }

        using var directoryLock = HostDirectoryLock.TryAcquire(HostPaths.Root);
        if (directoryLock is null)
            throw new InvalidOperationException(
                $"此目录已有 ShiroBot 正在运行（{HostPaths.Root}），无法离线导入。请先停止 ShiroBot，或在运行中的控制台 / Dashboard 执行 import。");

        var paths = DataMigrationPaths.Resolve(
            HostPaths.Root,
            parsed.ConfigPath,
            parsed.AdapterDirectory,
            parsed.PluginDirectory);
        var applied = DataMigrationService.ApplyImportFromArchive(paths, parsed.ArchivePath, parsed.Options);
        Console.WriteLine(FormatApplyResult(applied));
    }

    internal static string ResolveOutputPath(string hostRoot, string? requestedPath)
    {
        var defaultFileName = DataMigrationService.CreateDefaultArchiveFileName();
        if (string.IsNullOrWhiteSpace(requestedPath))
            return Path.Combine(hostRoot, "backup", defaultFileName);

        var trimmed = requestedPath.Trim();
        var endsWithSeparator = trimmed.EndsWith(Path.DirectorySeparatorChar) ||
                                trimmed.EndsWith(Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(trimmed);
        if (endsWithSeparator || Directory.Exists(full))
            return Path.Combine(full, defaultFileName);
        if (!full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return full + ".zip";
        return full;
    }

    internal static ExportArgs ParseExportArguments(string[] args, bool allowPathOverrides)
    {
        string? outputPath = null;
        string? configPath = null;
        string? adapterDirectory = null;
        string? pluginDirectory = null;
        var includeConfig = true;
        var includeAdapters = true;
        var includePlugins = true;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (allowPathOverrides && arg is "--config" or "-c")
            {
                configPath = ReadOptionValue(args, ref i, arg);
            }
            else if (allowPathOverrides && arg.Equals("--adapter-dir", StringComparison.OrdinalIgnoreCase))
            {
                adapterDirectory = ReadOptionValue(args, ref i, arg);
            }
            else if (allowPathOverrides && arg.Equals("--plugin-dir", StringComparison.OrdinalIgnoreCase))
            {
                pluginDirectory = ReadOptionValue(args, ref i, arg);
            }
            else if (arg is "--output" or "-o")
            {
                outputPath = ReadOptionValue(args, ref i, arg);
            }
            else if (arg.Equals("--no-config", StringComparison.OrdinalIgnoreCase))
            {
                includeConfig = false;
            }
            else if (arg.Equals("--no-adapters", StringComparison.OrdinalIgnoreCase))
            {
                includeAdapters = false;
            }
            else if (arg.Equals("--no-plugins", StringComparison.OrdinalIgnoreCase))
            {
                includePlugins = false;
            }
            else if (arg.StartsWith('-'))
            {
                throw new InvalidOperationException($"未知参数: {arg}");
            }
            else if (outputPath is null)
            {
                outputPath = arg;
            }
            else
            {
                throw new InvalidOperationException($"多余的位置参数: {arg}");
            }
        }

        return new ExportArgs(
            outputPath,
            configPath,
            adapterDirectory,
            pluginDirectory,
            new DataExportOptions(includeConfig, includeAdapters, includePlugins));
    }

    internal static ImportArgs ParseImportArguments(
        string[] args,
        bool allowPathOverrides,
        bool allowDryRun,
        bool allowNoRestart)
    {
        string? archivePath = null;
        string? configPath = null;
        string? adapterDirectory = null;
        string? pluginDirectory = null;
        var mode = DataImportMode.Replace;
        var modeSpecified = false;
        var preserveApiConfig = false;
        var dryRun = false;
        var noRestart = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (allowPathOverrides && arg is "--config" or "-c")
            {
                configPath = ReadOptionValue(args, ref i, arg);
            }
            else if (allowPathOverrides && arg.Equals("--adapter-dir", StringComparison.OrdinalIgnoreCase))
            {
                adapterDirectory = ReadOptionValue(args, ref i, arg);
            }
            else if (allowPathOverrides && arg.Equals("--plugin-dir", StringComparison.OrdinalIgnoreCase))
            {
                pluginDirectory = ReadOptionValue(args, ref i, arg);
            }
            else if (arg.Equals("--merge", StringComparison.OrdinalIgnoreCase))
            {
                if (modeSpecified && mode != DataImportMode.Merge)
                    throw new InvalidOperationException("不能同时指定 --merge 和 --replace。");
                mode = DataImportMode.Merge;
                modeSpecified = true;
            }
            else if (arg.Equals("--replace", StringComparison.OrdinalIgnoreCase))
            {
                if (modeSpecified && mode != DataImportMode.Replace)
                    throw new InvalidOperationException("不能同时指定 --merge 和 --replace。");
                mode = DataImportMode.Replace;
                modeSpecified = true;
            }
            else if (arg.Equals("--mode", StringComparison.OrdinalIgnoreCase))
            {
                var value = ReadOptionValue(args, ref i, arg);
                if (!DataMigrationService.TryParseImportMode(value, out var parsedMode))
                    throw new InvalidOperationException($"无效的导入模式: {value}（仅支持 replace 或 merge）。");
                if (modeSpecified && mode != parsedMode)
                    throw new InvalidOperationException("导入模式参数冲突。");
                mode = parsedMode;
                modeSpecified = true;
            }
            else if (arg.Equals("--preserve-api", StringComparison.OrdinalIgnoreCase))
            {
                preserveApiConfig = true;
            }
            else if (allowDryRun && arg.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
            {
                dryRun = true;
            }
            else if (allowNoRestart && arg.Equals("--no-restart", StringComparison.OrdinalIgnoreCase))
            {
                noRestart = true;
            }
            else if (arg.StartsWith('-'))
            {
                throw new InvalidOperationException($"未知参数: {arg}");
            }
            else if (archivePath is null)
            {
                archivePath = arg;
            }
            else
            {
                throw new InvalidOperationException($"多余的位置参数: {arg}");
            }
        }

        return new ImportArgs(
            archivePath,
            configPath,
            adapterDirectory,
            pluginDirectory,
            new DataImportOptions(mode, preserveApiConfig),
            dryRun,
            noRestart);
    }

    internal static string[] SplitCommandLine(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        char? quote = null;
        var inToken = false;

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote is not null)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
                inToken = true;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
            }
            else
            {
                current.Append(ch);
                inToken = true;
            }
        }

        if (quote is not null)
            throw new InvalidOperationException("命令行中存在未闭合的引号。");
        if (inToken) tokens.Add(current.ToString());
        return [.. tokens];
    }

    internal static string FormatExportResult(DataExportResult result)
    {
        var counts = result.Manifest.Counts;
        return new StringBuilder()
            .AppendLine("数据导出完成")
            .AppendLine($"  输出文件: {result.ArchivePath}")
            .AppendLine($"  压缩包大小: {FormatBytes(result.ArchiveBytes)}")
            .AppendLine(
                $"  包含文件: 共 {counts.TotalFiles} 个（config: {counts.ConfigFiles}，adapters: {counts.AdapterFiles}，plugins: {counts.PluginFiles}，原始大小 {FormatBytes(counts.TotalBytes)}）")
            .ToString()
            .TrimEnd();
    }

    internal static string FormatInspectionSummary(DataImportInspection inspection, string archivePath)
    {
        var builder = new StringBuilder()
            .AppendLine($"迁移包校验通过: {Path.GetFullPath(archivePath)}");
        if (inspection.Manifest is { } manifest)
            builder.AppendLine(
                $"  来源版本: ShiroBot {manifest.HostVersion}，导出时间: {manifest.ExportedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        builder.AppendLine(
            $"  包含内容: config={(inspection.HasConfig ? "是" : "否")}，adapters={inspection.AdapterFiles} 个文件，plugins={inspection.PluginFiles} 个文件（共 {inspection.TotalFiles} 个，{FormatBytes(inspection.TotalBytes)}）");
        if (inspection.Adapters.Count > 0)
            builder.AppendLine("  适配器目录: " + string.Join(", ", inspection.Adapters));
        if (inspection.Plugins.Count > 0)
            builder.AppendLine("  插件项: " + string.Join(", ", inspection.Plugins));
        foreach (var warning in inspection.Warnings)
            builder.AppendLine("  提示: " + warning);
        return builder.ToString().TrimEnd();
    }

    internal static string FormatApplyResult(DataImportApplyResult result)
    {
        return new StringBuilder()
            .AppendLine("数据导入完成")
            .AppendLine($"  导入模式: {DataMigrationService.FormatMode(result.Mode)}" +
                        (result.PreserveApiConfig ? "（已保留本机 [api] 配置）" : string.Empty))
            .AppendLine(
                $"  已写入: config={(result.ConfigApplied ? "1" : "0")}，adapters={result.AdapterFilesApplied}，plugins={result.PluginFilesApplied}（共 {result.TotalFilesApplied} 个文件）")
            .ToString()
            .TrimEnd();
    }

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    private static bool HasHelpFlag(string[] args) =>
        args.Any(arg => arg is "-h" or "--help" or "help");

    private static string ReadOptionValue(string[] args, ref int index, string option)
    {
        if (index + 1 >= args.Length)
            throw new InvalidOperationException($"参数 {option} 缺少值。");
        return args[++index];
    }

    private static void PrintOfflineExportUsage()
    {
        Console.WriteLine("用法:");
        Console.WriteLine(
            "  ShiroBot export [输出路径.zip|目录] [--no-config] [--no-adapters] [--no-plugins] [--config <path>] [--adapter-dir <path>] [--plugin-dir <path>]");
        Console.WriteLine("说明: 将 config.toml、adapters/ 与 plugins/ 压缩为迁移包（自动排除 .shirobot/native、.update、.tmp 等缓存/临时文件）。");
    }

    private static void PrintOfflineImportUsage()
    {
        Console.WriteLine("用法:");
        Console.WriteLine(
            "  ShiroBot import <迁移包.zip> [--replace|--merge] [--preserve-api] [--dry-run] [--config <path>] [--adapter-dir <path>] [--plugin-dir <path>]");
        Console.WriteLine("说明: 离线将迁移包导入当前 ShiroBot 数据目录（要求当前目录未运行 ShiroBot）。");
        Console.WriteLine("  --replace       清空并替换压缩包中包含的目录（默认）");
        Console.WriteLine("  --merge         覆盖合并同名文件，保留目标目录中多余的文件");
        Console.WriteLine("  --preserve-api  保留当前机器 config.toml 中的 [api] 节点（监听地址与 API 密钥）");
        Console.WriteLine("  --dry-run       仅校验并预览迁移包内容，不修改任何文件");
    }

    internal sealed record ExportArgs(
        string? OutputPath,
        string? ConfigPath,
        string? AdapterDirectory,
        string? PluginDirectory,
        DataExportOptions Options);

    internal sealed record ImportArgs(
        string? ArchivePath,
        string? ConfigPath,
        string? AdapterDirectory,
        string? PluginDirectory,
        DataImportOptions Options,
        bool DryRun,
        bool NoRestart);
}

internal sealed record DataMigrationConsoleOutcome(string Message, bool ExitConsoleLoop = false);

/// <summary>Interactive console commands: <c>export</c> and <c>import</c>.</summary>
internal sealed class DataMigrationConsoleCommands(
    HostConfiguration hostConfig,
    PluginManager pluginManager,
    HostRuntimeState runtimeState,
    HostPowerControl powerControl)
{
    private const string ExportUsage =
        "用法: export [输出路径.zip|目录] [--no-config] [--no-adapters] [--no-plugins]";

    private const string ImportUsage =
        "用法: import <迁移包.zip> [--replace|--merge] [--preserve-api] [--no-restart] | import status | import cancel";

    public DataMigrationConsoleOutcome HandleExport(string[] arguments)
    {
        if (arguments.Any(arg => arg is "-h" or "--help" or "help"))
            return new DataMigrationConsoleOutcome(ExportUsage);

        var parsed = DataMigrationCommand.ParseExportArguments(arguments, allowPathOverrides: false);
        var paths = ResolvePaths();
        var outputPath = DataMigrationCommand.ResolveOutputPath(hostConfig.Root, parsed.OutputPath);
        var result = DataMigrationService.ExportToFile(paths, outputPath, parsed.Options);
        return new DataMigrationConsoleOutcome(DataMigrationCommand.FormatExportResult(result));
    }

    public DataMigrationConsoleOutcome HandleImport(string[] arguments)
    {
        if (arguments.Length == 0 || arguments.Any(arg => arg is "-h" or "--help" or "help"))
            return new DataMigrationConsoleOutcome(ImportUsage);

        var paths = ResolvePaths();

        if (arguments.Length == 1 && arguments[0].Equals("status", StringComparison.OrdinalIgnoreCase))
        {
            var pending = DataMigrationService.GetPendingImport(paths);
            if (pending is null) return new DataMigrationConsoleOutcome("当前没有待应用的数据迁移任务。");

            return new DataMigrationConsoleOutcome(
                $"待应用迁移任务: 模式={pending.Mode}" +
                (pending.PreserveApiConfig ? "（保留 [api] 配置）" : string.Empty) +
                $"，文件数={pending.TotalFiles}（{DataMigrationCommand.FormatBytes(pending.TotalBytes)}），来源={pending.SourceFile ?? "未知"}，暂存时间={pending.StagedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}。执行 restart 后生效。");
        }

        if (arguments.Length == 1 && arguments[0].Equals("cancel", StringComparison.OrdinalIgnoreCase))
        {
            var discarded = DataMigrationService.DiscardPendingImport(paths);
            if (discarded) runtimeState.ClearRestartRecommendation("data-import");
            return new DataMigrationConsoleOutcome(discarded ? "已取消暂存的数据迁移任务。" : "当前没有待应用的数据迁移任务。");
        }

        var parsed = DataMigrationCommand.ParseImportArguments(arguments, allowPathOverrides: false, allowDryRun: false,
            allowNoRestart: true);
        if (string.IsNullOrWhiteSpace(parsed.ArchivePath))
            return new DataMigrationConsoleOutcome(ImportUsage);

        var inspection = DataMigrationService.InspectArchive(parsed.ArchivePath);
        var summary = DataMigrationCommand.FormatInspectionSummary(inspection, parsed.ArchivePath);

        var staged = DataMigrationService.StageImportFromArchive(paths, parsed.ArchivePath, parsed.Options,
            Path.GetFileName(parsed.ArchivePath));
        runtimeState.RecommendRestart("data-import",
            $"数据迁移包已暂存（模式: {staged.Mode}，共 {staged.TotalFiles} 个文件），重启宿主后生效。");

        if (parsed.NoRestart)
            return new DataMigrationConsoleOutcome(
                summary + Environment.NewLine + "数据迁移包已暂存，请执行 restart 重启宿主以完成导入。");

        var restart = powerControl.Restart();
        if (restart.Ok)
            return new DataMigrationConsoleOutcome(
                summary + Environment.NewLine + "数据迁移包已暂存。" + restart.Message,
                ExitConsoleLoop: true);

        return new DataMigrationConsoleOutcome(
            summary + Environment.NewLine + $"数据迁移包已暂存，但未能立即重启: {restart.Message}");
    }

    public IReadOnlyList<CH.ConsoleCommandOption> BuildCompletions() =>
    [
        new("export --no-config", "导出时不包含 config.toml"),
        new("export --no-adapters", "导出时不包含 adapters 目录"),
        new("export --no-plugins", "导出时不包含 plugins 目录"),
        new("import status", "查看待应用的暂存数据迁移任务"),
        new("import cancel", "取消待应用的暂存数据迁移任务")
    ];

    private DataMigrationPaths ResolvePaths()
    {
        var pluginRoot = string.IsNullOrWhiteSpace(pluginManager.PluginRootPath)
            ? Path.Combine(hostConfig.Root, "plugins")
            : pluginManager.PluginRootPath;
        return DataMigrationPaths.Resolve(
            hostConfig.Root,
            hostConfig.Manager.CoreConfigPath,
            hostConfig.AdapterDirectory,
            pluginRoot);
    }
}
