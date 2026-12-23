using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using ShiroBot.Metadata;
using ShiroBot.SDK.Core;

namespace ShiroBot.Plugins.Loading;

/// <summary>Reads the first concrete plugin's metadata without loading the DLL or resolving its dependencies.</summary>
internal static class PluginMetadataReader
{
    public static PluginProbeInfo? TryRead(string assemblyPath)
    {
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata) return null;

            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.TypeDefinitions)
            {
                var type = reader.GetTypeDefinition(handle);
                if ((type.Attributes & (TypeAttributes.Interface | TypeAttributes.Abstract)) != 0) continue;

                foreach (var attributeHandle in type.GetCustomAttributes())
                {
                    var attribute = reader.GetCustomAttribute(attributeHandle);
                    if (!IsPluginAttribute(reader, attribute)) continue;

                    var info = Decode(reader, FullName(reader, type.Namespace, type.Name), attribute);
                    if (info is not null) return info;
                }
            }
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException
                                       or ArgumentException or InvalidOperationException or OverflowException)
        {
            // Directory scans can encounter native DLLs, incomplete copies and malformed metadata.
            return null;
        }

        return null;
    }

    private static bool IsPluginAttribute(MetadataReader reader, CustomAttribute attribute)
    {
        var parent = attribute.Constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
            HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor)
                .GetDeclaringType(),
            _ => default(EntityHandle)
        };

        switch (parent.Kind)
        {
            case HandleKind.TypeReference:
                var reference = reader.GetTypeReference((TypeReferenceHandle)parent);
                return IsPluginType(reference.Namespace, reference.Name);
            case HandleKind.TypeDefinition:
                var definition = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                return IsPluginType(definition.Namespace, definition.Name);
            default:
                return false;
        }

        bool IsPluginType(StringHandle ns, StringHandle name) =>
            reader.StringComparer.Equals(name, nameof(BotPluginAttribute)) &&
            reader.StringComparer.Equals(ns, typeof(BotPluginAttribute).Namespace!);
    }

    private static PluginProbeInfo? Decode(MetadataReader reader, string typeName, CustomAttribute attribute)
    {
        var value = attribute.DecodeValue(new MetadataAttributeTypeProvider(reader));
        if (value.FixedArguments is not [{ Type.Kind: SerializationTypeCode.String, Value: string id }] ||
            string.IsNullOrWhiteSpace(id)) return null;

        return new PluginProbeInfo(
            TypeFullName: typeName,
            Id: id,
            Name: Text(nameof(BotPluginAttribute.Name)) ?? id,
            Version: Text(nameof(BotPluginAttribute.Version)) ?? "1.0.0",
            Description: Text(nameof(BotPluginAttribute.Description)),
            Author: Text(nameof(BotPluginAttribute.Author)),
            Category: Read(nameof(BotPluginAttribute.Category), SerializationTypeCode.Enum) is int category
                ? (PluginCategory)category : PluginCategory.Other,
            GithubRepo: Text(nameof(BotPluginAttribute.GithubRepo)),
            IsPluginSingleFile: Read(nameof(BotPluginAttribute.IsPluginSingleFile), SerializationTypeCode.Boolean) is true,
            SharedAssemblies: SplitList(Text(nameof(BotPluginAttribute.SharedAssemblies))),
            Dependencies: SplitList(Text(nameof(BotPluginAttribute.Dependencies))),
            Priority: Read(nameof(BotPluginAttribute.Priority), SerializationTypeCode.Int32) is int priority
                ? priority : BotPluginAttribute.DefaultPriority,
            Models: ReadModels(nameof(BotPluginAttribute.Models)),
            DependencyOnly: Read(nameof(BotPluginAttribute.DependencyOnly), SerializationTypeCode.Boolean) is true);

        string? Text(string name) => Read(name, SerializationTypeCode.String) as string;

        IReadOnlyList<string>? ReadModels(string name)
        {
            if (Read(name, SerializationTypeCode.SZArray) is not
                ImmutableArray<CustomAttributeTypedArgument<MetadataAttributeType>> items || items.IsDefault)
                return null;
            var models = new List<string>(items.Length);
            foreach (var item in items)
            {
                if (item.Value is not string raw) return null;
                var trimmed = raw.Trim();
                if (!IsValidModelName(trimmed)) return null;
                if (!models.Contains(trimmed, StringComparer.OrdinalIgnoreCase)) models.Add(trimmed);
            }

            return models;
        }

        // Most plugins declare only a few properties. Avoid a dictionary and ignore unknown SDK additions.
        object? Read(string name, SerializationTypeCode kind)
        {
            for (var i = value.NamedArguments.Length - 1; i >= 0; i--)
            {
                var argument = value.NamedArguments[i];
                if (argument.Type.Kind == kind && argument.Name == name) return argument.Value;
            }

            return null;
        }
    }

    private static bool IsValidModelName(string value)
    {
        if (value.Length == 0 || !char.IsAsciiLetter(value[0])) return false;
        for (var i = 1; i < value.Length; i++)
        {
            var ch = value[i];
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-')) return false;
        }

        return true;
    }

    private static string[] SplitList(string? value) =>
        string.IsNullOrWhiteSpace(value) ? [] : value
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static string FullName(MetadataReader reader, StringHandle ns, StringHandle name) =>
        ns.IsNil ? reader.GetString(name) : $"{reader.GetString(ns)}.{reader.GetString(name)}";
}
