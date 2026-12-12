using System.Globalization;

namespace SysMon.Metrics;

/// <summary>Parses /etc/passwd into uid to user name. Static and never throws; malformed lines are skipped, the first entry of a uid wins.</summary>
public static class PasswdParser
{
    public static IReadOnlyDictionary<int, string> Parse(string? content)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrEmpty(content)) return map;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            // name:passwd:uid:gid:gecos:home:shell
            if (raw.IsEmpty || raw[0] == '#') continue;
            var first = raw.IndexOf(':');
            if (first <= 0) continue;
            var rest = raw[(first + 1)..];
            var second = rest.IndexOf(':');
            if (second < 0) continue;
            rest = rest[(second + 1)..];
            var third = rest.IndexOf(':');
            var uidText = third < 0 ? rest : rest[..third];
            if (int.TryParse(uidText, NumberStyles.None, CultureInfo.InvariantCulture, out var uid))
                map.TryAdd(uid, raw[..first].ToString());
        }
        return map;
    }
}
