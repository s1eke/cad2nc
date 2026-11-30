using System.Text.Json;

namespace Cad2Nc.Application;

/// <summary>Shared strict JSON object and primitive validation helpers for task and parameter storage.</summary>
internal static class StrictJsonReader
{
    internal static Dictionary<string, JsonElement> ReadObject(
        JsonElement element,
        string label,
        IReadOnlyCollection<string>? required = null,
        IReadOnlyCollection<string>? optional = null,
        bool allowUnknown = false,
        bool trailingPeriod = false)
    {
        var suffix = trailingPeriod ? "。" : "";
        if (element.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"{label}须为完整对象{suffix}");

        HashSet<string>? known = null;
        if (!allowUnknown && (required is not null || optional is not null))
        {
            known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (required is not null)
                foreach (var field in required) known.Add(field);
            if (optional is not null)
                foreach (var field in optional) known.Add(field);
        }

        var properties = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in element.EnumerateObject())
        {
            if (known is not null && !known.Contains(item.Name))
                throw new InvalidDataException($"{label}包含不支持的字段：{item.Name}{suffix}");
            if (!properties.TryAdd(item.Name, item.Value))
                throw new InvalidDataException($"{label}包含重复字段：{item.Name}{suffix}");
        }

        if (required is not null)
        {
            foreach (var field in required)
                if (!properties.ContainsKey(field))
                    throw new InvalidDataException($"{label}缺少必填字段：{field}{suffix}");
        }

        return properties;
    }

    internal static void ValidateKnownProperties(
        IReadOnlyDictionary<string, JsonElement> properties,
        IEnumerable<string> allowed,
        string label,
        bool trailingPeriod = false)
    {
        var suffix = trailingPeriod ? "。" : "";
        var known = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var property in properties.Keys)
            if (!known.Contains(property))
                throw new InvalidDataException($"{label}包含不支持的字段：{property}{suffix}");
    }

    internal static void RequireProperties(
        IReadOnlyDictionary<string, JsonElement> properties,
        IEnumerable<string> required,
        string label,
        bool trailingPeriod = false)
    {
        var suffix = trailingPeriod ? "。" : "";
        foreach (var field in required)
            if (!properties.ContainsKey(field))
                throw new InvalidDataException($"{label}缺少必填字段：{field}{suffix}");
    }

    internal static string ReadText(JsonElement element, string label, bool trailingPeriod = false) =>
        element.ValueKind == JsonValueKind.String
            ? element.GetString()!
            : throw new InvalidDataException($"{label}须为文字{(trailingPeriod ? "。" : "")}");

    internal static int ReadInt32(JsonElement element, string label, bool trailingPeriod = false) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var value)
            ? value
            : throw new InvalidDataException($"{label}须为整数{(trailingPeriod ? "。" : "")}");

    internal static double ReadFiniteDouble(JsonElement element, string label, bool trailingPeriod = false) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var value) && double.IsFinite(value)
            ? value
            : throw new InvalidDataException($"{label}须为有限数值{(trailingPeriod ? "。" : "")}");

    internal static bool ReadBoolean(JsonElement element, string label, bool trailingPeriod = false) =>
        element.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? element.GetBoolean()
            : throw new InvalidDataException($"{label}须为布尔值{(trailingPeriod ? "。" : "")}");

    internal static T ReadEnum<T>(JsonElement element, string label, bool trailingPeriod = false) where T : struct, Enum
    {
        var value = ReadText(element, label, trailingPeriod);
        return Enum.GetNames<T>().Contains(value, StringComparer.OrdinalIgnoreCase) &&
               Enum.TryParse<T>(value, true, out var result)
            ? result
            : throw new InvalidDataException($"{label}无效{(trailingPeriod ? "。" : "")}");
    }

    internal static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}
