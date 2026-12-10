using System.Globalization;

namespace SysMon.Metrics;

public static class LoadAvgParser
{
    /// <summary>Parses /proc/loadavg ("0.90 0.53 0.52 1/2636 3574"). Null if the first three fields are not numbers.</summary>
    public static LoadAvg? Parse(string content)
    {
        var parts = content.Split((char[]?)null, 4, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3) return null;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var l1)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var l5)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var l15))
            return null;
        return new LoadAvg(l1, l5, l15);
    }
}
