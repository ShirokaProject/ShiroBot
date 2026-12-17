using System.Collections;
using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using ShiroBot.Metadata;
using ShiroBot.SDK.Config;

namespace ShiroBot.Configuration.Schema;

/// <summary>Reads component metadata without loading disabled assemblies or running their constructors.</summary>
internal static class ComponentConfigSchemaReader
{
    private const int MaxConfigSectionDepth = 6;

    private static readonly HashSet<string> ConfigListTypeNames =
    [
        with(StringComparer.Ordinal),
        "List`1", "IList`1", "IReadOnlyList`1", "ICollection`1", "IReadOnlyCollection`1", "IEnumerable`1",
        "HashSet`1", "ISet`1", "IReadOnlySet`1", "SortedSet`1", "Collection`1", "ImmutableArray`1", "ImmutableList`1"
    ];

    private static readonly HashSet<string> ConfigTextTypeNames =
    [
        with(StringComparer.Ordinal),
        "System.Uri", "System.Version", "System.DateTime", "System.DateTimeOffset", "System.TimeSpan",
        "System.Guid", "System.DateOnly", "System.TimeOnly", "System.Char", "System.String"
    ];

    /// <summary>
    ///     Builds the config schema of an assembly that is loaded in the host, including the host itself.
    ///     Metadata is read from memory, so this also works for single-file publishes where
    ///     <see cref="Assembly.Location" /> is empty.
    /// </summary>
    internal static ConfigSchemaItem[] Read(Assembly loadedAssembly)
    {
        return Read(null, loadedAssembly);
    }

    /// <summary>
    ///     Builds the config schema of a component. Initialized property defaults are only read when
    ///     <paramref name="loadedAssembly" /> is supplied; unloaded component files are inspected as metadata only.
    /// </summary>
    internal static unsafe ConfigSchemaItem[] Read(string? assemblyPath, Assembly? loadedAssembly = null)
    {
        try
        {
            if (loadedAssembly is not null)
            {
                var configType = ConfigTypeResolver.FindDeclaredConfigType(loadedAssembly);
                if (configType is not null &&
                    configType.Assembly.TryGetRawMetadata(out var configBlob, out var configLength))
                    try
                    {
                        return BuildComponentConfigSchema(new MetadataReader(configBlob, configLength),
                            configType.Assembly, configType.FullName);
                    }
                    finally
                    {
                        GC.KeepAlive(configType.Assembly);
                    }
            }

            if (loadedAssembly is not null && loadedAssembly.TryGetRawMetadata(out var blob, out var length))
                try
                {
                    return BuildComponentConfigSchema(new MetadataReader(blob, length), loadedAssembly);
                }
                finally
                {
                    GC.KeepAlive(loadedAssembly);
                }

            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath)) return [];

            var declaredConfig = ConfigTypeResolver.FindDeclaredConfigMetadata(assemblyPath);
            if (declaredConfig is not null)
            {
                using var configStream = File.OpenRead(declaredConfig.Value.Path);
                using var configPe = new PEReader(configStream);
                return BuildComponentConfigSchema(configPe.GetMetadataReader(), null, declaredConfig.Value.Name);
            }

            using var stream = File.OpenRead(assemblyPath);
            using var peReader = new PEReader(stream);
            return !peReader.HasMetadata
                ? []
                : BuildComponentConfigSchema(peReader.GetMetadataReader(), loadedAssembly);
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
                                       or ArgumentException or OverflowException)
        {
            return [];
        }
    }

    private static ConfigSchemaItem[] BuildComponentConfigSchema(MetadataReader reader, Assembly? loadedAssembly,
        string? declaredTypeName = null)
    {
        TypeDefinitionHandle configTypeHandle = default;
        foreach (var typeHandle in reader.TypeDefinitions)
        {
            var type = reader.GetTypeDefinition(typeHandle);
            if (declaredTypeName is not null)
            {
                var ns = reader.GetString(type.Namespace);
                var name = reader.GetString(type.Name);
                if ((string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}") == declaredTypeName)
                {
                    configTypeHandle = typeHandle;
                    break;
                }

                continue;
            }

            var explicitlyMarked = type.GetCustomAttributes().Any(attributeHandle =>
            {
                var attribute = reader.GetCustomAttribute(attributeHandle);
                return GetCustomAttributeTypeName(reader, attribute.Constructor)
                    .EndsWith("ConfigModelAttribute", StringComparison.Ordinal);
            });
            if (explicitlyMarked ||
                reader.GetString(type.Name).Equals("PluginConfig", StringComparison.OrdinalIgnoreCase))
            {
                configTypeHandle = typeHandle;
                break;
            }

            if (configTypeHandle.IsNil && type.GetProperties().Any(propertyHandle =>
                    ReadConfigFieldAttribute(reader,
                        reader.GetPropertyDefinition(propertyHandle).GetCustomAttributes()) is not null))
                configTypeHandle = typeHandle;
        }

        if (configTypeHandle.IsNil) return [];
        var configType = reader.GetTypeDefinition(configTypeHandle);
        var typeNamespace = reader.GetString(configType.Namespace);
        var typeName = reader.GetString(configType.Name);
        var configTypeName = string.IsNullOrEmpty(typeNamespace) ? typeName : $"{typeNamespace}.{typeName}";
        var runtimeDefaults = ReadConfigModelDefaults(loadedAssembly, configTypeName);
        return BuildConfigSchemaFields(reader, configTypeHandle, runtimeDefaults, [configTypeHandle]);
    }

    private static ConfigSchemaItem[] BuildConfigSchemaFields(
        MetadataReader reader,
        TypeDefinitionHandle typeHandle,
        IReadOnlyDictionary<string, object?> defaults,
        IReadOnlyList<TypeDefinitionHandle> path)
    {
        var type = reader.GetTypeDefinition(typeHandle);
        return
        [
            .. type.GetProperties()
                .Select(propertyHandle =>
                    CreateConfigSchemaItem(reader, reader.GetPropertyDefinition(propertyHandle), defaults, path))
                .OfType<ConfigSchemaItem>()
        ];
    }

    private static ConfigSchemaItem? CreateConfigSchemaItem(
        MetadataReader reader,
        PropertyDefinition property,
        IReadOnlyDictionary<string, object?> runtimeDefaults,
        IReadOnlyList<TypeDefinitionHandle> path)
    {
        var accessors = property.GetAccessors();
        if (accessors.Getter.IsNil || accessors.Setter.IsNil) return null;
        var getter = reader.GetMethodDefinition(accessors.Getter);
        var setter = reader.GetMethodDefinition(accessors.Setter);
        if ((getter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
            (setter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public ||
            (getter.Attributes & MethodAttributes.Static) != 0 ||
            (setter.Attributes & MethodAttributes.Static) != 0) return null;

        var propertyName = reader.GetString(property.Name);
        if (string.IsNullOrWhiteSpace(propertyName)) return null;

        var field = ReadConfigFieldAttribute(reader, property.GetCustomAttributes());
        var key = ConfigSchemaItem.NormalizeKey(propertyName);
        var shape = ReadConfigPropertyShape(reader, property);
        var valueType = shape.Kind;
        var enumOptions = shape.IsEnum ? field?.Options : null;
        var type = string.IsNullOrWhiteSpace(field?.Type)
            ? valueType
            : field.Type!;
        var defaultValue = field?.Default is { } explicitDefault
            ? ParseConfigDefaultValue(explicitDefault, valueType, enumOptions)
            : runtimeDefaults.TryGetValue(key, out var initializedValue)
                ? initializedValue
                : GetTypeSystemDefault(valueType);

        return new ConfigSchemaItem(
            key,
            string.IsNullOrWhiteSpace(field?.Label) ? propertyName : field.Label!,
            type,
            field?.Description ?? string.Empty,
            field?.Placeholder,
            field?.Options ?? [],
            field is not null && !double.IsNaN(field.Min) ? field.Min : null,
            field is not null && !double.IsNaN(field.Max) ? field.Max : null,
            field?.GroupLabel ?? field?.Group ?? string.Empty,
            field?.Group ?? string.Empty,
            field?.GroupLabel ?? string.Empty,
            field?.GroupIcon ?? string.Empty,
            field?.GroupDescription ?? string.Empty,
            field?.Order,
            field?.GroupOrder,
            ReadConfigFieldConditions(reader, property.GetCustomAttributes()),
            defaultValue,
            valueType)
        {
            Fields = ReadSectionFields(shape, defaultValue as IReadOnlyDictionary<string, object?>),
            ItemType = shape.Kind == "array" ? shape.Item?.Kind ?? "string" : null,
            ItemFields = shape is { Kind: "array", Item: { } item } ? ReadSectionFields(item, null) : null
        };

        ConfigSchemaItem[]? ReadSectionFields(ConfigTypeShape section,
            IReadOnlyDictionary<string, object?>? sectionDefaults)
        {
            if (section.Kind != "section" || section.Section.IsNil) return null;
            // A model that references itself would recurse forever; stop and let the editor fall back to JSON.
            if (path.Count >= MaxConfigSectionDepth || path.Contains(section.Section)) return [];
            return BuildConfigSchemaFields(
                reader,
                section.Section,
                sectionDefaults ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                [.. path, section.Section]);
        }
    }

    private static object? ParseConfigDefaultValue(object value, string valueType, string[]? enumOptions = null)
    {
        if (value is not string text)
        {
            if (valueType == "string" && value is IConvertible)
                return Convert.ToString(value, CultureInfo.InvariantCulture);
            return ConvertSchemaDefault(value);
        }

        switch (valueType)
        {
            case "boolean":
                return bool.Parse(text);
            case "integer":
                if (enumOptions is { Length: > 0 } &&
                    Array.FindIndex(enumOptions, option => string.Equals(option, text, StringComparison.Ordinal)) is
                        >= 0 and var enumIndex)
                    return (long)enumIndex;
                if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integerValue))
                    return integerValue;
                return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var unsignedValue)
                    ? unsignedValue
                    : throw new InvalidOperationException($"配置字段默认值不是有效整数: {text}");
            case "number":
                return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var numberValue)
                    ? numberValue
                    : throw new InvalidOperationException($"配置字段默认值不是有效数字: {text}");
            case "array":
                return JsonSerializer.Deserialize<JsonElement>(text);
            default:
                return text;
        }
    }

    private static object? GetTypeSystemDefault(string valueType)
    {
        return valueType switch
        {
            "boolean" => false,
            "integer" => 0L,
            "number" => 0D,
            "string" => string.Empty,
            "array" => Array.Empty<object>(),
            _ => null
        };
    }

    /// <summary>
    ///     Converts an initialized config value into the JSON shape the API uses: config objects become
    ///     dictionaries keyed by their TOML (snake_case) names, so nested defaults line up with nested fields.
    /// </summary>
    private static object? ConvertSchemaDefault(object? value, int depth = 0)
    {
        return value switch
        {
            null => null,
            Enum enumValue => enumValue.ToString(),
            string or bool or byte or sbyte or short or ushort or int or uint or long or ulong or float or double
                or decimal => value,
            _ when depth >= MaxConfigSectionDepth => null,
            IDictionary map => map.Keys.Cast<object>().ToDictionary(
                key => Convert.ToString(key, CultureInfo.InvariantCulture) ?? string.Empty,
                key => ConvertSchemaDefault(map[key], depth + 1),
                StringComparer.OrdinalIgnoreCase),
            IEnumerable values => values.Cast<object?>()
                .Select(item => ConvertSchemaDefault(item, depth + 1)).ToArray(),
            DateTime or DateTimeOffset or TimeSpan or Guid or Uri or Version => Convert.ToString(value,
                CultureInfo.InvariantCulture),
            _ => value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
                .ToDictionary(
                    property => ConfigSchemaItem.NormalizeKey(property.Name),
                    property => ConvertSchemaDefault(property.GetValue(value), depth + 1),
                    StringComparer.OrdinalIgnoreCase)
        };
    }

    /// <summary>
    ///     Reads initialized property values from a config model that is already loaded in the host.
    ///     Assemblies that are not loaded (disabled or not yet started components) are never loaded or
    ///     executed just to render a schema; their fields fall back to explicit or CLR defaults.
    /// </summary>
    private static Dictionary<string, object?> ReadConfigModelDefaults(Assembly? loadedAssembly, string configTypeName)
    {
        var defaults = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (loadedAssembly is null) return defaults;

        try
        {
            var configType = loadedAssembly.GetType(configTypeName, false, false);
            if (configType is null || configType.IsAbstract || configType.GetConstructor(Type.EmptyTypes) is null)
                return defaults;

            var instance = Activator.CreateInstance(configType)!;
            foreach (var property in configType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
                try
                {
                    defaults[ConfigSchemaItem.NormalizeKey(property.Name)] = ConvertSchemaDefault(property.GetValue(instance));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A computed property isn't a config default.
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            defaults.Clear();
        }

        return defaults;
    }

    private static ConfigFieldConditionSchema[] ReadConfigFieldConditions(
        MetadataReader reader, CustomAttributeHandleCollection attributes)
    {
        var conditions = new List<ConfigFieldConditionSchema>();
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            var effect = GetCustomAttributeTypeName(reader, attribute.Constructor) switch
            {
                nameof(ConfigVisibleWhenAttribute) => "visible",
                nameof(ConfigEnabledWhenAttribute) => "enabled",
                _ => null
            };
            if (effect is null) continue;

            var args = attribute.DecodeValue(new MetadataAttributeTypeProvider(reader));
            if (args.NamedArguments.Length != 0 ||
                args.FixedArguments is not [{ Value: string field }, { Value: int comparison }, { Value: string value }] ||
                string.IsNullOrWhiteSpace(field)) continue;

            var operation = (ConfigConditionOperator)comparison switch
            {
                ConfigConditionOperator.Equal => "eq",
                ConfigConditionOperator.NotEqual => "ne",
                ConfigConditionOperator.GreaterThan => "gt",
                ConfigConditionOperator.GreaterThanOrEqual => "gte",
                ConfigConditionOperator.LessThan => "lt",
                ConfigConditionOperator.LessThanOrEqual => "lte",
                _ => null
            };
            if (operation is not null)
                conditions.Add(new ConfigFieldConditionSchema(effect, ConfigSchemaItem.NormalizeKey(field), operation, value));
        }

        return [.. conditions];
    }

    private static ConfigFieldMetadata? ReadConfigFieldAttribute(MetadataReader reader,
        CustomAttributeHandleCollection attributes)
    {
        foreach (var handle in attributes)
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (GetCustomAttributeTypeName(reader, attribute.Constructor) != nameof(ConfigFieldAttribute)) continue;

            var args = attribute.DecodeValue(new MetadataAttributeTypeProvider(reader));
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var arg in args.NamedArguments)
                if (arg.Name is not null) values[arg.Name] = Unwrap(arg.Value);

            return new ConfigFieldMetadata
            {
                Description = args.FixedArguments is [{ Value: string description }] ? description : string.Empty,
                Label = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Label)) as string,
                Type = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Type)) as string,
                Placeholder = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Placeholder)) as string,
                Group = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Group)) as string,
                GroupLabel = values.GetValueOrDefault(nameof(ConfigFieldAttribute.GroupLabel)) as string,
                GroupIcon = values.GetValueOrDefault(nameof(ConfigFieldAttribute.GroupIcon)) as string,
                GroupDescription = values.GetValueOrDefault(nameof(ConfigFieldAttribute.GroupDescription)) as string,
                Order = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Order)) as int?,
                GroupOrder = values.GetValueOrDefault(nameof(ConfigFieldAttribute.GroupOrder)) as int?,
                Min = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Min)) as double? ?? double.NaN,
                Max = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Max)) as double? ?? double.NaN,
                Default = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Default)),
                Options = values.GetValueOrDefault(nameof(ConfigFieldAttribute.Options)) is object?[] options
                    ? [.. options.Select(option => option as string ?? string.Empty)]
                    : []
            };
        }

        return null;

        static object? Unwrap(object? value) =>
            value is ImmutableArray<CustomAttributeTypedArgument<MetadataAttributeType>> array
                ? array.Select(item => Unwrap(item.Value)).ToArray()
                : value;
    }

    private static string GetCustomAttributeTypeName(MetadataReader reader, EntityHandle constructor)
    {
        return constructor.Kind switch
        {
            HandleKind.MemberReference => GetTypeName(reader,
                reader.GetMemberReference((MemberReferenceHandle)constructor).Parent),
            HandleKind.MethodDefinition => GetTypeName(reader,
                reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()),
            _ => string.Empty
        };
    }

    private static string GetTypeName(MetadataReader reader, EntityHandle handle)
    {
        return handle.Kind switch
        {
            HandleKind.TypeReference => reader.GetString(reader.GetTypeReference((TypeReferenceHandle)handle).Name),
            HandleKind.TypeDefinition => reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)handle).Name),
            _ => string.Empty
        };
    }

    private static ConfigTypeShape ReadConfigPropertyShape(MetadataReader reader, PropertyDefinition property)
    {
        var blob = reader.GetBlobReader(property.Signature);
        _ = blob.ReadByte();
        _ = blob.ReadCompressedInteger();
        try
        {
            return ReadConfigTypeShape(reader, ref blob);
        }
        catch (BadImageFormatException)
        {
            return new ConfigTypeShape("string");
        }
    }

    private static ConfigTypeShape ReadConfigTypeShape(MetadataReader reader, ref BlobReader blob)
    {
        while (true)
        {
            var code = blob.ReadSignatureTypeCode();
            switch (code)
            {
                case SignatureTypeCode.RequiredModifier:
                case SignatureTypeCode.OptionalModifier:
                    _ = blob.ReadTypeHandle();
                    continue;
                case SignatureTypeCode.Boolean:
                    return new ConfigTypeShape("boolean");
                case SignatureTypeCode.SByte or SignatureTypeCode.Byte or SignatureTypeCode.Int16
                    or SignatureTypeCode.UInt16 or
                    SignatureTypeCode.Int32 or SignatureTypeCode.UInt32 or SignatureTypeCode.Int64
                    or SignatureTypeCode.UInt64 or
                    SignatureTypeCode.IntPtr or SignatureTypeCode.UIntPtr:
                    return new ConfigTypeShape("integer");
                case SignatureTypeCode.Single or SignatureTypeCode.Double:
                    return new ConfigTypeShape("number");
                case SignatureTypeCode.String or SignatureTypeCode.Char:
                    return new ConfigTypeShape("string");
                case SignatureTypeCode.Object:
                    return new ConfigTypeShape("object");
                case SignatureTypeCode.SZArray:
                    return new ConfigTypeShape("array", Item: ReadConfigTypeShape(reader, ref blob));
                case SignatureTypeCode.TypeHandle:
                    return ShapeOfNamedType(reader, blob.ReadTypeHandle());
                case SignatureTypeCode.GenericTypeInstance:
                {
                    _ = blob.ReadSignatureTypeCode();
                    var genericType = blob.ReadTypeHandle();
                    var count = blob.ReadCompressedInteger();
                    var arguments = new ConfigTypeShape[count];
                    for (var index = 0; index < count; index++)
                        arguments[index] = ReadConfigTypeShape(reader, ref blob);
                    var (_, name) = GetConfigTypeName(reader, genericType);
                    if (name == "Nullable`1" && count == 1) return arguments[0];
                    if (ConfigListTypeNames.Contains(name) && count == 1)
                        return new ConfigTypeShape("array", Item: arguments[0]);
                    return new ConfigTypeShape("object");
                }
                default:
                    return new ConfigTypeShape("string");
            }
        }
    }

    private static ConfigTypeShape ShapeOfNamedType(MetadataReader reader, EntityHandle handle)
    {
        if (IsEnumType(reader, handle)) return new ConfigTypeShape("integer", IsEnum: true);
        var (ns, name) = GetConfigTypeName(reader, handle);
        var fullName = ns.Length == 0 ? name : $"{ns}.{name}";
        if (fullName == "System.Decimal") return new ConfigTypeShape("number");
        if (ConfigTextTypeNames.Contains(fullName)) return new ConfigTypeShape("string");
        return handle.Kind == HandleKind.TypeDefinition
            ? new ConfigTypeShape("section", (TypeDefinitionHandle)handle)
            : new ConfigTypeShape("object");
    }

    private static (string Namespace, string Name) GetConfigTypeName(MetadataReader reader, EntityHandle handle)
    {
        return handle.Kind switch
        {
            HandleKind.TypeDefinition => (
                reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)handle).Namespace),
                reader.GetString(reader.GetTypeDefinition((TypeDefinitionHandle)handle).Name)),
            HandleKind.TypeReference => (
                reader.GetString(reader.GetTypeReference((TypeReferenceHandle)handle).Namespace),
                reader.GetString(reader.GetTypeReference((TypeReferenceHandle)handle).Name)),
            _ => (string.Empty, string.Empty)
        };
    }

    private static bool IsEnumType(MetadataReader reader, EntityHandle typeHandle)
    {
        if (typeHandle.Kind != HandleKind.TypeDefinition) return false;
        return reader.GetTypeDefinition((TypeDefinitionHandle)typeHandle).GetFields()
            .Any(field => string.Equals(reader.GetString(reader.GetFieldDefinition(field).Name), "value__",
                StringComparison.Ordinal));
    }

    private sealed class ConfigFieldMetadata
    {
        public string Description { get; init; } = string.Empty;
        public string? Label { get; init; }
        public string? Type { get; init; }
        public string[] Options { get; init; } = [];
        public double Min { get; init; } = double.NaN;
        public double Max { get; init; } = double.NaN;
        public string? Placeholder { get; init; }
        public string? Group { get; init; }
        public string? GroupLabel { get; init; }
        public string? GroupIcon { get; init; }
        public string? GroupDescription { get; init; }
        public int? Order { get; init; }
        public int? GroupOrder { get; init; }
        public object? Default { get; init; }
    }

    /// <summary>
    ///     Shape of a config property for the editor: <c>section</c> is a nested config class with known
    ///     fields, <c>object</c> a free-form table (dictionary), <c>array</c> a list of <see cref="Item" />.
    /// </summary>
    private sealed record ConfigTypeShape(
        string Kind,
        TypeDefinitionHandle Section = default,
        ConfigTypeShape? Item = null,
        bool IsEnum = false);
}
