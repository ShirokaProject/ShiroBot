using System.Text.Json.Serialization;

namespace ShiroBot.Configuration.Schema;

internal sealed record ConfigSchemaItem(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("description")]
    string Description,
    [property: JsonPropertyName("placeholder")]
    string? Placeholder,
    [property: JsonPropertyName("options")]
    string[] Options,
    [property: JsonPropertyName("min")] double? Min,
    [property: JsonPropertyName("max")] double? Max,
    [property: JsonPropertyName("group")] string Group,
    [property: JsonPropertyName("group_id")]
    string GroupId,
    [property: JsonPropertyName("group_label")]
    string GroupLabel,
    [property: JsonPropertyName("group_icon")]
    string GroupIcon,
    [property: JsonPropertyName("group_description")]
    string GroupDescription,
    [property: JsonPropertyName("order")] int? Order,
    [property: JsonPropertyName("group_order")]
    int? GroupOrder,
    [property: JsonPropertyName("conditions")]
    IReadOnlyList<ConfigFieldConditionSchema> Conditions,
    [property: JsonPropertyName("default_value")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    object? DefaultValue,
    [property: JsonIgnore] string ValueType)
{
    internal static string NormalizeKey(string key)
    {
        if (key.Contains('_')) return key.Trim().ToLowerInvariant();

        var chars = new List<char>(key.Length + 4);
        foreach (var ch in key.Trim())
        {
            if (char.IsUpper(ch) && chars.Count > 0) chars.Add('_');
            chars.Add(char.ToLowerInvariant(ch));
        }

        return new string([.. chars]);
    }

    /// <summary>Fields of a <c>section</c> value; keys are relative to this item.</summary>
    [JsonPropertyName("fields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConfigSchemaItem>? Fields { get; init; }

    /// <summary>Element kind of an <c>array</c> value: boolean, integer, number, string, section or object.</summary>
    [JsonPropertyName("item_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItemType { get; init; }

    /// <summary>Fields of each element when <see cref="ItemType" /> is <c>section</c>.</summary>
    [JsonPropertyName("item_fields")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConfigSchemaItem>? ItemFields { get; init; }
}

internal sealed record ConfigFieldConditionSchema(
    [property: JsonPropertyName("effect")] string Effect,
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("operator")]
    string Operator,
    [property: JsonPropertyName("value")] string Value);
