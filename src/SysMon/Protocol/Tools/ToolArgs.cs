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
}
