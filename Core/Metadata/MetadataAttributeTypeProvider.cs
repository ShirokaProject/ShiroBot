using System.Reflection.Metadata;

namespace ShiroBot.Metadata;

/// <summary>Only the encoded kind matters. No plugin type is ever materialized as a runtime Type.</summary>
internal sealed class MetadataAttributeTypeProvider : ICustomAttributeTypeProvider<SerializationTypeCode>
{
    public static readonly MetadataAttributeTypeProvider Instance = new();

    public SerializationTypeCode GetPrimitiveType(PrimitiveTypeCode typeCode) =>
        typeCode == PrimitiveTypeCode.Object ? SerializationTypeCode.TaggedObject : (SerializationTypeCode)typeCode;

    public SerializationTypeCode GetSystemType() => SerializationTypeCode.Type;
    public bool IsSystemType(SerializationTypeCode type) => type == SerializationTypeCode.Type;
    public SerializationTypeCode GetSZArrayType(SerializationTypeCode elementType) => SerializationTypeCode.SZArray;

    // The SDK plugin and configuration attributes use Int32-backed enums.
    public PrimitiveTypeCode GetUnderlyingEnumType(SerializationTypeCode type) => PrimitiveTypeCode.Int32;

    public SerializationTypeCode GetTypeFromSerializedName(string name) =>
        name == "System.Type" ? SerializationTypeCode.Type : SerializationTypeCode.Enum;

    public SerializationTypeCode GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle,
        byte rawTypeKind)
    {
        var type = reader.GetTypeDefinition(handle);
        return GetTypeFromSerializedName(reader.GetString(type.Namespace) + "." + reader.GetString(type.Name));
    }

    public SerializationTypeCode GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle,
        byte rawTypeKind)
    {
        var type = reader.GetTypeReference(handle);
        return GetTypeFromSerializedName(reader.GetString(type.Namespace) + "." + reader.GetString(type.Name));
    }
}
