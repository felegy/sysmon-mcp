using System.Globalization;
using System.Text.Json;

namespace SysMon.Protocol.Payloads;

internal static class PayloadUtil
{
    private const long Mib = 1024 * 1024;

    public static long ToMib(long bytes) => bytes / Mib;

    /// <summary>Number with <paramref name="digits"/> decimals; null (also for NaN/Infinity) becomes JSON null.</summary>
    public static void Number(Utf8JsonWriter w, string name, double? value, int digits = 1)
    {
        if (value is { } v && double.IsFinite(v)) w.WriteNumber(name, Math.Round(v, digits));
        else w.WriteNull(name);
    }

    /// <summary>Like <see cref="Number"/>, but an unknown value is left out.</summary>
    public static void KnownNumber(Utf8JsonWriter w, string name, double? value, int digits = 1)
    {
        if (value is { } v && double.IsFinite(v)) w.WriteNumber(name, Math.Round(v, digits));
    }

    /// <summary>A string that is left out when unknown.</summary>
    public static void KnownString(Utf8JsonWriter w, string name, string? value)
    {
        if (value is not null) w.WriteString(name, value);
    }

    public static void Long(Utf8JsonWriter w, string name, long? value)
    {
        if (value is { } v) w.WriteNumber(name, v);
        else w.WriteNull(name);
    }

    public static string Iso(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}
