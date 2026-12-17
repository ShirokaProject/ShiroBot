using System.Reflection.Metadata;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;

namespace ShiroBot.Metadata;

internal sealed record MetadataAttributeType(SerializationTypeCode Kind, string? FullName = null,
    string? AssemblyName = null, PrimitiveTypeCode? EnumUnderlyingType = null, MetadataAttributeType? ElementType = null);

/// <summary>Retains type identity and enum width without loading inspected assemblies.</summary>
internal sealed class MetadataAttributeTypeProvider(MetadataReader metadata)
    : ICustomAttributeTypeProvider<MetadataAttributeType>
{
    private readonly string _assemblyName = metadata.GetString(metadata.GetAssemblyDefinition().Name);

    public MetadataAttributeType GetPrimitiveType(PrimitiveTypeCode typeCode) =>
        new(typeCode == PrimitiveTypeCode.Object ? SerializationTypeCode.TaggedObject : (SerializationTypeCode)typeCode);

    public MetadataAttributeType GetSystemType() => new(SerializationTypeCode.Type, "System.Type");
    public bool IsSystemType(MetadataAttributeType type) => type.Kind == SerializationTypeCode.Type;
    public MetadataAttributeType GetSZArrayType(MetadataAttributeType elementType) =>
        new(SerializationTypeCode.SZArray, ElementType: elementType);

    public PrimitiveTypeCode GetUnderlyingEnumType(MetadataAttributeType type)
    {
        if (type.EnumUnderlyingType is { } underlying) return underlying;
        // Only these external SDK enums have a known contract. Unknown types must never guess a blob width.
        if (type.AssemblyName == typeof(PluginCategory).Assembly.GetName().Name &&
            (type.FullName == typeof(PluginCategory).FullName || type.FullName == typeof(ConfigConditionOperator).FullName))
            return PrimitiveTypeCode.Int32;
        throw new BadImageFormatException($"Cannot resolve enum storage type: {type.FullName}, {type.AssemblyName}.");
    }

    public MetadataAttributeType GetTypeFromSerializedName(string name)
    {
        var separator = name.IndexOf(',');
        var fullName = (separator < 0 ? name : name[..separator]).Trim();
        var assembly = separator < 0 ? _assemblyName : name[(separator + 1)..].Split(',')[0].Trim();
        if (fullName == "System.Type") return GetSystemType();
        if (assembly == _assemblyName)
            foreach (var handle in metadata.TypeDefinitions)
                if (DefinitionName(metadata, handle) == fullName)
                    return GetTypeFromDefinition(metadata, handle, 0);
        return new MetadataAttributeType(SerializationTypeCode.Enum, fullName, assembly);
    }

    public MetadataAttributeType GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle,
        byte rawTypeKind)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = DefinitionName(reader, handle);
        if (name == "System.Type") return GetSystemType();
        PrimitiveTypeCode? underlying = null;
        foreach (var fieldHandle in type.GetFields())
        {
            var field = reader.GetFieldDefinition(fieldHandle);
            if (!reader.StringComparer.Equals(field.Name, "value__")) continue;
            var signature = reader.GetBlobReader(field.Signature);
            if (signature.ReadSignatureHeader().Kind != SignatureKind.Field)
                throw new BadImageFormatException($"Invalid enum field signature: {name}.");
            var code = signature.ReadSignatureTypeCode();
            underlying = code switch
            {
                SignatureTypeCode.SByte => PrimitiveTypeCode.SByte,
                SignatureTypeCode.Byte => PrimitiveTypeCode.Byte,
                SignatureTypeCode.Int16 => PrimitiveTypeCode.Int16,
                SignatureTypeCode.UInt16 => PrimitiveTypeCode.UInt16,
                SignatureTypeCode.Int32 => PrimitiveTypeCode.Int32,
                SignatureTypeCode.UInt32 => PrimitiveTypeCode.UInt32,
                SignatureTypeCode.Int64 => PrimitiveTypeCode.Int64,
                SignatureTypeCode.UInt64 => PrimitiveTypeCode.UInt64,
                _ => throw new BadImageFormatException($"Invalid enum storage type: {name}.")
            };
            break;
        }
        return new MetadataAttributeType(SerializationTypeCode.Enum, name,
            reader.GetString(reader.GetAssemblyDefinition().Name), underlying);
    }

    public MetadataAttributeType GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle,
        byte rawTypeKind)
    {
        var reference = reader.GetTypeReference(handle);
        if (reference.ResolutionScope.Kind == HandleKind.TypeReference)
        {
            var parent = GetTypeFromReference(reader, (TypeReferenceHandle)reference.ResolutionScope, rawTypeKind);
            return new MetadataAttributeType(SerializationTypeCode.Enum,
                parent.FullName + "+" + reader.GetString(reference.Name), parent.AssemblyName);
        }
        var fullName = FullName(reader, reference.Namespace, reference.Name);
        if (fullName == "System.Type") return GetSystemType();
        if (reference.ResolutionScope.Kind != HandleKind.AssemblyReference)
            return GetTypeFromSerializedName(fullName);
        var assembly = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope).Name);
        return new MetadataAttributeType(SerializationTypeCode.Enum, fullName, assembly);
    }

    private static string DefinitionName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        return type.IsNested
            ? DefinitionName(reader, type.GetDeclaringType()) + "+" + reader.GetString(type.Name)
            : FullName(reader, type.Namespace, type.Name);
    }

    private static string FullName(MetadataReader reader, StringHandle ns, StringHandle name) =>
        string.IsNullOrEmpty(reader.GetString(ns)) ? reader.GetString(name)
            : reader.GetString(ns) + "." + reader.GetString(name);
}
