using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ShiroBot.Configuration.Schema;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Parsing;

namespace ShiroBot.Configuration;

/// <summary>Validates a whole patch before applying changed keys through the existing TOML editor.</summary>
internal static class ComponentConfigFile
{
    internal static IReadOnlyDictionary<string, object?> Read(string configPath)
    {
        if (!File.Exists(configPath)) return new Dictionary<string, object?>();

        return Parse(File.ReadAllText(configPath));
    }

    private static IReadOnlyDictionary<string, object?> Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Dictionary<string, object?>();
        var model = TomlSerializer.Deserialize<Dictionary<string, object?>>(text);
        return model?.ToDictionary(pair => pair.Key, pair => ConvertTomlValue(pair.Value))
               ?? new Dictionary<string, object?>();
    }

    private static object? ConvertTomlValue(object? value)
    {
        return value switch
        {
            TomlTable table => table.ToDictionary(pair => pair.Key, pair => ConvertTomlValue(pair.Value)),
            TomlTableArray tables => tables.Select(ConvertTomlValue).ToArray(),
            TomlArray array => array.Select(ConvertTomlValue).ToArray(),
            _ => value
        };
    }

    internal static void ApplyPatch(
        ConfigManager configManager,
        string configPath,
        JsonElement patch,
        IReadOnlyList<ConfigSchemaItem> schema)
    {
        if (patch.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("config 必须是对象。");

        var fields = new Dictionary<string, ConfigSchemaItem>(StringComparer.OrdinalIgnoreCase);
        AddSchemaFields(fields, schema, string.Empty);

        // Validate everything before writing anything, so a rejected save never leaves a half-written file.
        var writes = new List<(string Key, object? Value)>();
        CollectComponentConfigPatch(fields, patch, string.Empty, writes);

        configManager.ApplyChanges(configPath, original => PlanChanges(Parse(original), writes));
    }

    private static IEnumerable<TomlChange> PlanChanges(IReadOnlyDictionary<string, object?> current,
        IEnumerable<(string Key, object? Value)> writes)
    {
        foreach (var (key, value) in writes)
        {
            // The dashboard submits the whole config; unchanged values are skipped so untouched
            // tables, [[arrays]] and their formatting stay exactly as the user wrote them.
            var exists = TryGetConfigValue(current, key, out var existing);
            if (exists && ConfigValuesEqual(existing, value)) continue;
            // Tables and lists of tables have several TOML forms ([key], [[key]], inline) and must be
            // replaced as a whole; plain values and plain lists are updated in place.
            var replace = ContainsConfigTable(value) || (exists && ContainsConfigTable(existing));
            yield return new TomlChange(key, value, replace ? TomlChangeKind.Replace : TomlChangeKind.Set);
        }
    }

    private static void AddSchemaFields(Dictionary<string, ConfigSchemaItem> map, IEnumerable<ConfigSchemaItem> items,
        string prefix)
    {
        foreach (var item in items)
        {
            var key = prefix + item.Key;
            map.TryAdd(key, item);
            if (item.Fields is { } fields) AddSchemaFields(map, fields, key + ".");
        }
    }

    private static void CollectComponentConfigPatch(
        IReadOnlyDictionary<string, ConfigSchemaItem> schema,
        JsonElement patch,
        string prefix,
        List<(string Key, object? Value)> writes)
    {
        foreach (var property in patch.EnumerateObject())
        {
            var segment = ConfigSchemaItem.NormalizeKey(property.Name);
            var key = prefix.Length == 0 ? segment : $"{prefix}.{segment}";
            schema.TryGetValue(key, out var field);
            if (property.Value.ValueKind == JsonValueKind.Object && field?.ValueType != "object")
            {
                if (field is not null && field.ValueType != "section")
                    throw new InvalidOperationException($"配置项 {key} 的值类型不符合 Schema ({field.ValueType})。");
                // A known section is written field by field, keeping keys that the submitted object omits.
                CollectComponentConfigPatch(schema, property.Value, key, writes);
                continue;
            }

            var value = ConvertJsonValue(property.Value);
            if (field is not null) ValidateConfigValue(field, key, value);
            writes.Add((key, value));
        }
    }

    private static bool TryGetConfigValue(IReadOnlyDictionary<string, object?> config, string keyPath,
        out object? value)
    {
        value = null;
        object? node = config;
        foreach (var part in keyPath.Split('.'))
        {
            if (node is not IReadOnlyDictionary<string, object?> && node is not IDictionary<string, object?>)
                return false;
            var found = node switch
            {
                IReadOnlyDictionary<string, object?> readOnly => readOnly.FirstOrDefault(pair =>
                    string.Equals(pair.Key, part, StringComparison.OrdinalIgnoreCase)),
                IDictionary<string, object?> writable => writable.FirstOrDefault(pair =>
                    string.Equals(pair.Key, part, StringComparison.OrdinalIgnoreCase)),
                _ => default
            };
            if (found.Key is null) return false;
            node = found.Value;
        }

        value = node;
        return true;
    }

    private static bool ConfigValuesEqual(object? left, object? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left is string || right is string)
            return string.Equals(Convert.ToString(left, CultureInfo.InvariantCulture),
                       Convert.ToString(right, CultureInfo.InvariantCulture), StringComparison.Ordinal) &&
                   left is string == right is string;
        if (left is bool || right is bool)
            return left is bool leftBool && right is bool rightBool && leftBool == rightBool;
        if (IsConfigNumber(left) && IsConfigNumber(right))
            return Convert.ToDecimal(left, CultureInfo.InvariantCulture) ==
                   Convert.ToDecimal(right, CultureInfo.InvariantCulture);
        if (left is IEnumerable<KeyValuePair<string, object?>> leftTable &&
            right is IEnumerable<KeyValuePair<string, object?>> rightTable)
        {
            var a = leftTable.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            var b = rightTable.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            return a.Count == b.Count && a.All(pair =>
                b.TryGetValue(pair.Key, out var other) && ConfigValuesEqual(pair.Value, other));
        }

        if (left is not IEnumerable leftItems || right is not IEnumerable rightItems)
        {
            return string.Equals(Convert.ToString(left, CultureInfo.InvariantCulture),
                Convert.ToString(right, CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        {
            var a = leftItems.Cast<object?>().ToArray();
            var b = rightItems.Cast<object?>().ToArray();
            return a.Length == b.Length && a.Zip(b).All(pair => ConfigValuesEqual(pair.First, pair.Second));
        }
    }

    private static bool ContainsConfigTable(object? value)
    {
        return value is IEnumerable<KeyValuePair<string, object?>> ||
               value is IEnumerable items and not string &&
               items.Cast<object?>().Any(item => item is IEnumerable<KeyValuePair<string, object?>>);
    }

    private static bool IsConfigNumber(object value)
    {
        return value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;
    }

    private static void ValidateConfigValue(ConfigSchemaItem field, string key, object? value)
    {
        var valid = field.ValueType switch
        {
            "boolean" => value is bool,
            // Numeric strings are rejected: they would be saved as TOML strings and fail typed loading.
            "integer" => value is not string && TryGetDouble(value, out var integer) && double.IsInteger(integer),
            "number" => value is not string && TryGetDouble(value, out _),
            "array" => value is object?[] items && items.All(item => IsValidConfigItem(field.ItemType, item)),
            "string" => value is string,
            "section" or "object" => value is IDictionary<string, object?>,
            _ => true
        };
        valid = valid || (value is null && field.ValueType == "string");
        if (!valid)
            throw new InvalidOperationException(field.ValueType == "array"
                ? $"配置项 {key} 必须是元素类型为 {field.ItemType ?? "string"} 的列表。"
                : $"配置项 {key} 的值类型不符合 Schema ({field.ValueType})。");

        // Each [[table]] is written as a unit, but its known fields have the same constraints as a section.
        if (field.ItemFields is { Count: > 0 } itemFields && value is object?[] entries)
            for (var i = 0; i < entries.Length; i++)
                ValidateTable(itemFields, $"{key}[{i}]", entries[i]);
        if (field.Fields is { Count: > 0 } fields) ValidateTable(fields, key, value);

        if (field.Options.Length > 0 && value is not null)
        {
            var optionValue = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            var optionMatches = field.Options.Contains(optionValue, StringComparer.Ordinal);
            // For enum properties, ConfigField.Options contains member labels while the
            // serialized config value is the enum's numeric ordinal (0, 1, ...).
            if (!optionMatches && field is { Type: "select", ValueType: "integer" } &&
                TryGetDouble(value, out var enumValue) && double.IsInteger(enumValue) &&
                enumValue >= 0 && enumValue < field.Options.Length)
                optionMatches = true;

            if (!optionMatches)
                throw new InvalidOperationException($"配置项 {key} 的值不在允许选项中。");
        }

        if (field.Min is null && field.Max is null) return;
        if (value is null || !TryGetDouble(value, out var number))
            throw new InvalidOperationException($"配置项 {key} 必须是数字。");
        if ((field.Min is { } lower && number < lower) || (field.Max is { } upper && number > upper))
            throw new InvalidOperationException($"配置项 {key} 超出允许范围。");
    }

    private static void ValidateTable(IReadOnlyList<ConfigSchemaItem> fields, string key, object? value)
    {
        if (value is not IDictionary<string, object?> table) return;
        foreach (var (name, child) in table)
        {
            var normalized = ConfigSchemaItem.NormalizeKey(name);
            var field = fields.FirstOrDefault(item => item.Key.Equals(normalized, StringComparison.OrdinalIgnoreCase));
            if (field is not null) ValidateConfigValue(field, $"{key}.{field.Key}", child);
        }
    }

    private static bool IsValidConfigItem(string? itemType, object? item)
    {
        return itemType switch
        {
            "boolean" => item is bool,
            "integer" => item is not string && TryGetDouble(item, out var integer) && double.IsInteger(integer),
            "number" => item is not string && TryGetDouble(item, out _),
            "string" => item is string,
            "section" or "object" => item is IDictionary<string, object?>,
            _ => true
        };
    }

    private static object? ConvertJsonValue(JsonElement value)
    {
        // Unaccepted JSON kinds are deliberately rejected by the default branch.
        // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.Array => value.EnumerateArray().Select(ConvertJsonValue).ToArray(),
            // Tables keep their submitted key order so a rewritten [[array]] reads like the original.
            JsonValueKind.Object => value.EnumerateObject().Aggregate(
                new OrderedDictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                (table, property) =>
                {
                    table[property.Name] = ConvertJsonValue(property.Value);
                    return table;
                }),
            JsonValueKind.Null => null,
            _ => throw new InvalidOperationException("配置值只能是字符串、数字、布尔值、数组、对象或 null。")
        };
    }

    private static bool TryGetDouble(object? value, out double number)
    {
        switch (value)
        {
            case double doubleValue:
                number = doubleValue;
                return true;
            case long longValue:
                number = longValue;
                return true;
            case int intValue:
                number = intValue;
                return true;
            case string text
                when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
                number = parsed;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    internal static string GetRevision(string content)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
    }

    internal static string? ValidateToml(string content)
    {
        try
        {
            SyntaxParser.ParseStrict(content);
            TomlSerializer.Deserialize<Dictionary<string, object?>>(content);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ex.Message;
        }
    }
}
