using System.Text.Json;

namespace SysMon.Protocol.Tools;

internal static class ToolArgs
{
    /// <summary>
    /// An optional integer argument, clamped to min..max. Absent or null gives the default; any other non-integer
    /// value gives an error message.
    /// </summary>
    public static (long Value, string? Error) OptionalInt(JsonElement? args, string name, long def, long min, long max)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty(name, out var v)
            || v.ValueKind == JsonValueKind.Null)
            return (def, null);

        if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n))
            return (def, $"argument '{name}' must be an integer");
        return (Math.Clamp(n, min, max), null);
    }

    /// <summary>An optional boolean argument; absent or null gives false.</summary>
    public static (bool Value, string? Error) OptionalBool(JsonElement? args, string name)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty(name, out var v)
            || v.ValueKind == JsonValueKind.Null)
            return (false, null);

        return v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? (v.ValueKind == JsonValueKind.True, null)
            : (false, $"argument '{name}' must be a boolean");
    }

    /// <summary>An optional string argument that must be one of <paramref name="allowed"/>; absent or null gives the default.</summary>
    public static (string Value, string? Error) OptionalEnum(JsonElement? args, string name, string def, params string[] allowed)
    {
        if (args is not { ValueKind: JsonValueKind.Object } a || !a.TryGetProperty(name, out var v)
            || v.ValueKind == JsonValueKind.Null)
            return (def, null);

        if (v.ValueKind == JsonValueKind.String && v.GetString() is { } s && Array.IndexOf(allowed, s) >= 0) return (s, null);
        return (def, $"argument '{name}' must be one of: {string.Join(", ", allowed)}");
    }
}
