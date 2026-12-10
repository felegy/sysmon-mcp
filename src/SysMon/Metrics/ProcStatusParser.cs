using System.Globalization;

namespace SysMon.Metrics;

public static class ProcStatusParser
{
    /// <summary>Parses /proc/&lt;pid&gt;/status. Kernel threads have no VmRSS (RssBytes 0). Null without a Name line.</summary>
    public static ProcStatus? Parse(string content)
    {
        string? name = null;
        long rss = 0;

        foreach (var line in content.AsSpan().EnumerateLines())
        {
            if (line.StartsWith("Name:", StringComparison.Ordinal))
            {
                name = line[5..].Trim().ToString();
            }
            else if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
            {
                var rest = line[6..].Trim();
                var space = rest.IndexOf(' ');
                var number = space < 0 ? rest : rest[..space];
                if (long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var kb)) rss = kb * 1024;
            }
        }

        return string.IsNullOrEmpty(name) ? null : new ProcStatus(name, rss);
    }
}
