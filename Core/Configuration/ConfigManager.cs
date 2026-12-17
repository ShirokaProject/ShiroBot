using System.Globalization;
using System.Text;
using System.Text.Json;
using ShiroBot.Hosting.Runtime;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.Terminal;
using Tomlyn;
using Tomlyn.Serialization;

namespace ShiroBot.Configuration;

public class ConfigManager(string? coreConfigPath = null)
{
    internal string CoreConfigPath { get; } = string.IsNullOrWhiteSpace(coreConfigPath)
        ? Path.Combine(HostPaths.Root, "config.toml")
        : Path.GetFullPath(coreConfigPath);

    private readonly TomlSerializerOptions _options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        IndentSize = 4,
        MaxDepth = 64,
        DefaultIgnoreCondition = TomlIgnoreCondition.WhenWritingNull
    };

    public async Task<CoreConfig> LoadCoreConfig()
    {
        try
        {
            if (File.Exists(CoreConfigPath))
            {
                var text = await File.ReadAllTextAsync(CoreConfigPath).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text) &&
                    TomlSerializer.Deserialize<CoreConfig>(text, _options) is { } loaded) return loaded;
            }

            // A concurrent save may have populated the file since the initial read.
            using var fileLock = ConfigFileLock.Acquire(CoreConfigPath);
            var current = ReadText(CoreConfigPath);
            if (!string.IsNullOrWhiteSpace(current) &&
                TomlSerializer.Deserialize<CoreConfig>(current, _options) is { } existing) return existing;

            BotLog.Info("未找到配置文件，正在创建默认配置...");
            var defaults = CreateConfigDefaults<CoreConfig>();
            WriteIfChanged(CoreConfigPath, current, SerializeToml(defaults, _options));
            return defaults;
        }
        catch (Exception ex)
        {
            throw new Exception($"加载配置时出错:{ex.Message}", ex);
        }
    }

    public T? LoadPluginConfig<T>(string pluginDirectory) where T : class, new()
    {
        return LoadScopedConfig<T>(pluginDirectory, "插件目录");
    }

    public T? LoadAdapterConfig<T>(string adapterDirectory) where T : class, new()
    {
        return LoadScopedConfig<T>(adapterDirectory, "适配器目录");
    }

    public T? LoadConfig<T>(string configPath, string scopeName) where T : class, new()
    {
        try
        {
            var path = Path.GetFullPath(configPath);
            using var fileLock = ConfigFileLock.Acquire(path);
            var defaults = CreateConfigDefaults<T>();
            var serialized = SerializeToml(defaults, _options);
            if (!File.Exists(path))
            {
                WriteIfChanged(path, string.Empty, serialized);
                ConsoleOutput.Warning($"未找到{scopeName}配置文件 {path}，已生成默认配置，请前往配置。");
                return defaults;
            }

            var original = File.ReadAllText(path);
            var merged = TomlDocumentEditor.MergeToml(original, serialized, overwriteExisting: false);
            var config = TomlSerializer.Deserialize<T>(merged, _options);
            WriteIfChanged(path, original, merged);
            return config;
        }
        catch (Exception ex)
        {
            throw new Exception($"加载{scopeName}配置时出错: {configPath} - {ex.Message}", ex);
        }
    }

    public void SavePluginConfig<T>(string pluginDirectory, T config) where T : class
    {
        SaveScopedConfig(pluginDirectory, config);
    }

    public void SaveAdapterConfig<T>(string adapterDirectory, T config) where T : class
    {
        SaveScopedConfig(adapterDirectory, config);
    }

    public T? LoadScopedConfig<T>(string directory, string scopeName) where T : class, new()
    {
        return LoadConfig<T>(Path.Combine(directory, "config.toml"), scopeName);
    }

    public void SaveScopedConfig<T>(string directory, T config) where T : class
    {
        SaveConfig(Path.Combine(directory, "config.toml"), config);
    }

    public void SaveConfig<T>(string configPath, T config) where T : class
    {
        var path = Path.GetFullPath(configPath);
        using var fileLock = ConfigFileLock.Acquire(path);
        var original = ReadText(path);
        var merged = TomlDocumentEditor.MergeToml(original, SerializeToml(config, _options), overwriteExisting: true);
        WriteIfChanged(path, original, merged);
    }

    public void SetConfigValue(string configPath, string keyPath, object? value)
    {
        ApplyChanges(configPath, [new TomlChange(keyPath, value)]);
    }

    public void RemoveConfigValue(string configPath, string keyPath)
    {
        ReplaceConfigValue(configPath, keyPath, null, true);
    }

    /// <summary>Replaces or removes an entire subtree, including any nested tables and arrays of tables.</summary>
    public void ReplaceConfigValue(string configPath, string keyPath, object? value, bool remove = false)
    {
        ApplyChanges(configPath, [new TomlChange(keyPath, value,
            remove ? TomlChangeKind.Remove : TomlChangeKind.Replace)]);
    }

    internal void ApplyChanges(string configPath, IEnumerable<TomlChange> changes) =>
        ApplyChanges(configPath, _ => changes);

    // Plan from the same snapshot we edit. No intermediate version reaches a file watcher.
    internal void ApplyChanges(string configPath, Func<string, IEnumerable<TomlChange>> plan)
    {
        var path = Path.GetFullPath(configPath);
        using var fileLock = ConfigFileLock.Acquire(path);
        var original = ReadText(path);
        var updated = TomlDocumentEditor.Apply(original, plan(original));
        WriteIfChanged(path, original, updated);
    }

    private static string ReadText(string path) => File.Exists(path) ? File.ReadAllText(path) : string.Empty;

    private static void WriteIfChanged(string path, string original, string updated)
    {
        if (updated == original) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, updated);
    }

    private static bool IsTomlHeader(string trimmed)
    {
        if (!trimmed.StartsWith('[') || !trimmed.EndsWith(']')) return false;

        if (trimmed.StartsWith("[[") && trimmed.EndsWith("]]")) return trimmed[2..^2].Trim().Length > 0;

        return trimmed[1..^1].Trim().Length > 0;
    }

    private static bool TryGetTomlKey(string line, out string key)
    {
        key = string.Empty;
        var trimmed = line.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#') || trimmed.StartsWith('[')) return false;

        var equalsIndex = trimmed.IndexOf('=');
        if (equalsIndex <= 0) return false;

        key = trimmed[..equalsIndex].Trim();
        return !string.IsNullOrEmpty(key);
    }

    private static string SerializeToml<T>(T config, TomlSerializerOptions options) where T : class
    {
        var toml = FormatToml(TomlSerializer.Serialize(config, options));
        var comments = typeof(T).GetProperties()
            .Select(property => new
            {
                Key = JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name),
                Field = property.GetCustomAttributes(typeof(ConfigFieldAttribute), true)
                    .OfType<ConfigFieldAttribute>()
                    .FirstOrDefault()
            })
            .Where(item => item.Field is not null)
            .ToDictionary(
                item => item.Key,
                item => CreateConfigCommentLines(item.Field!),
                StringComparer.OrdinalIgnoreCase);

        if (comments.Count == 0) return toml;

        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var result = new List<string>(lines.Length + comments.Count * 2);
        var inTopLevel = true;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (IsTomlHeader(trimmed)) inTopLevel = false;

            if (inTopLevel && TryGetTomlKey(line, out var key) && comments.TryGetValue(key, out var commentLines))
                result.AddRange(commentLines);

            result.Add(line);
        }

        return string.Join(Environment.NewLine, result).TrimEnd() + Environment.NewLine;
    }

    private static T CreateConfigDefaults<T>() where T : class, new()
    {
        var config = new T();
        foreach (var property in typeof(T).GetProperties())
        {
            if (!property.CanWrite) continue;
            var field = property.GetCustomAttributes(typeof(ConfigFieldAttribute), true)
                .OfType<ConfigFieldAttribute>()
                .FirstOrDefault();
            if (field?.Default is not { } declaredDefault) continue;

            var targetType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            object? value;
            if (targetType.IsInstanceOfType(declaredDefault)) value = declaredDefault;
            else if (targetType.IsEnum)
                value = declaredDefault is string enumName
                    ? Enum.Parse(targetType, enumName, true)
                    : Enum.ToObject(targetType, declaredDefault);
            else if (targetType.IsArray) value = ConvertArrayDefault(declaredDefault, targetType);
            else value = Convert.ChangeType(declaredDefault, targetType, CultureInfo.InvariantCulture);
            property.SetValue(config, value);
        }

        return config;
    }

    /// <summary>
    ///     数组默认值。枚举数组逐个转换，名称和数值都接受：组件自己定义的枚举交给 JsonSerializer 的话，
    ///     反射元数据缓存会拉住组件可回收的程序集，而且默认的 JSON 转换不认枚举名称。
    /// </summary>
    private static object? ConvertArrayDefault(object declaredDefault, Type arrayType)
    {
        var elementType = arrayType.GetElementType()!;
        var enumType = Nullable.GetUnderlyingType(elementType) ?? elementType;
        if (!enumType.IsEnum)
            return declaredDefault is string json
                ? JsonSerializer.Deserialize(json, arrayType)
                : JsonSerializer.Deserialize(JsonSerializer.Serialize(declaredDefault), arrayType);

        object?[] items = declaredDefault switch
        {
            string json =>
            [
                // Unaccepted JSON kinds are deliberately rejected by the default branch.
                // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault
                .. JsonSerializer.Deserialize<JsonElement[]>(json)!.Select(item => item.ValueKind switch
                {
                    JsonValueKind.String => (object?)item.GetString(),
                    JsonValueKind.Number => item.GetInt64(),
                    JsonValueKind.Null => null,
                    _ => throw new FormatException($"Enum array default must contain names or numbers: {json}")
                })
            ],
            Array array => [.. array.Cast<object?>()],
            _ => throw new FormatException($"Unsupported default for {arrayType.Name}: {declaredDefault}")
        };
        var result = Array.CreateInstance(elementType, items.Length);
        for (var i = 0; i < items.Length; i++)
            result.SetValue(items[i] switch
            {
                null => null,
                string name => Enum.Parse(enumType, name, true),
                var number => Enum.ToObject(enumType, Convert.ToInt64(number, CultureInfo.InvariantCulture))
            }, i);
        return result;
    }

    private static List<string> CreateConfigCommentLines(ConfigFieldAttribute field)
    {
        var comments = new List<string>();
        AddComment(field.Label);
        AddComment(field.Description);

        if (field.Options.Length > 0) AddComment("Options: " + string.Join(", ", field.Options));

        if (!double.IsNaN(field.Min) || !double.IsNaN(field.Max))
        {
            var min = double.IsNaN(field.Min) ? "-inf" : field.Min.ToString(CultureInfo.InvariantCulture);
            var max = double.IsNaN(field.Max) ? "+inf" : field.Max.ToString(CultureInfo.InvariantCulture);
            AddComment($"Range: {min}..{max}");
        }

        if (!string.IsNullOrWhiteSpace(field.Placeholder)) AddComment("Placeholder: " + field.Placeholder);

        return comments;

        void AddComment(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            foreach (var line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                var normalized = line.Trim();
                if (normalized.Length == 0) continue;
                var comment = "# " + normalized;
                if (!comments.Contains(comment, StringComparer.Ordinal)) comments.Add(comment);
            }
        }
    }

    private static string FormatToml(string toml)
    {
        var lines = toml.Replace("\r\n", "\n").Split('\n');
        var builder = new StringBuilder();

        foreach (var line in lines)
        {
            var trimmed = line.TrimStart();
            var isTableHeader = trimmed.StartsWith('[') && trimmed.EndsWith(']');

            if (isTableHeader && builder.Length > 0)
            {
                var current = builder.ToString();
                if (!current.EndsWith("\n\n", StringComparison.Ordinal)) builder.AppendLine();
            }

            builder.AppendLine(line);
        }

        return builder.ToString();
    }
}
