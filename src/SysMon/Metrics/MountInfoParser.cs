using System.Globalization;
using System.Text;

namespace SysMon.Metrics;

public static class MountInfoParser
{
    /// <summary>Parses mountinfo text in file order. Malformed lines are skipped; never throws.</summary>
    public static IReadOnlyList<MountInfoEntry> Parse(string text)
    {
        var list = new List<MountInfoEntry>();
        foreach (var line in text.Split('\n'))
        {
            var entry = ParseLine(line);
            if (entry is not null) list.Add(entry);
        }
        return list;
    }

    private static MountInfoEntry? ParseLine(string line)
    {
        var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // id parent maj:min root mountpoint options [optional...] - fstype source [superoptions]
        if (f.Length < 9) return null;
        if (!int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;
        if (!int.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)) return null;
        var colon = f[2].IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == f[2].Length - 1) return null;

        var sep = Array.IndexOf(f, "-", 6);
        if (sep < 0 || f.Length < sep + 3) return null;

        var mountPoint = Unescape(f[4]);
        if (mountPoint.Length == 0 || mountPoint[0] != '/') return null;

        return new MountInfoEntry(
            id, parent, f[2], Unescape(f[3]), mountPoint, f[5],
            f[sep + 1], Unescape(f[sep + 2]), f.Length > sep + 3 ? f[sep + 3] : "");
    }

    /// <summary>Decodes \ooo octal escapes (space is \040, tab \011, newline \012, backslash \134) as UTF-8 bytes.</summary>
    internal static string Unescape(string s)
    {
        if (!s.Contains('\\', StringComparison.Ordinal)) return s;
        var bytes = new List<byte>(s.Length);
        var plainStart = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\' || i + 3 >= s.Length || !IsOct(s[i + 1]) || !IsOct(s[i + 2]) || !IsOct(s[i + 3])) continue;
            bytes.AddRange(Encoding.UTF8.GetBytes(s[plainStart..i]));
            bytes.Add((byte)(((s[i + 1] - '0') << 6) | ((s[i + 2] - '0') << 3) | (s[i + 3] - '0')));
            i += 3;
            plainStart = i + 1;
        }
        bytes.AddRange(Encoding.UTF8.GetBytes(s[plainStart..]));
        return Encoding.UTF8.GetString([.. bytes]);
    }

    private static bool IsOct(char c) => c is >= '0' and <= '7';
}
