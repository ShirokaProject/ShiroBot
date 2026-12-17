using System.Text.Json;

namespace ShiroBot.Configuration;

internal static class ConfigPatchValues
{
    public static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.String) throw new InvalidOperationException($"{propertyName} 必须是字符串");

        value = property.GetString() ?? string.Empty;
        return true;
    }

    /// <summary>解析平台 ID 数组：同时接受字符串和数字元素（数字会转为字符串）。</summary>
    public static bool TryGetIdArray(JsonElement element, string propertyName, out string[] value)
    {
        value = [];
        if (!element.TryGetProperty(propertyName, out var property)) return false;
        if (property.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"{propertyName} 必须是字符串或数字数组");

        value =
        [
            // Unaccepted JSON kinds are deliberately rejected by the default branch.
            // ReSharper disable once SwitchExpressionHandlesSomeKnownEnumValuesWithExceptionInDefault
            .. property.EnumerateArray().Select(item => item.ValueKind switch
            {
                JsonValueKind.String => item.GetString() ?? string.Empty,
                JsonValueKind.Number => item.GetRawText(),
                _ => throw new InvalidOperationException($"{propertyName} 必须是字符串或数字数组")
            })
        ];
        return true;
    }

}
