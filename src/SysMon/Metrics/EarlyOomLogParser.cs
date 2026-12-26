using System.Globalization;

namespace SysMon.Metrics;

/// <summary>
/// One OOM kill as the <c>earlyoom</c> tool lists it. <c>At</c> is the journal's ISO timestamp as written (null when the
/// line has none). <c>Killer</c> is "earlyoom" (parsed from its log) or "kernel" (the kernel OOM killer, see
/// <see cref="KernelOomKill"/>; then <c>Signal</c> is SIGKILL, <c>Constraint</c> is memcg, global or null, <c>Memcg</c> the
/// cgroup that hit its limit and <c>MemoryMaxMib</c> its limit when known).
/// </summary>
public sealed record EarlyOomKill(string? At, string Signal, int Pid, string Name, long? RssMib, int? Uid = null,
    KillIdentity? Identity = null, string Killer = EarlyOomKill.EarlyOomKiller, string? Constraint = null,
    string? Memcg = null, long? MemoryMaxMib = null, int? OomScoreAdj = null)
{
    public const string EarlyOomKiller = "earlyoom";
    public const string KernelKiller = "kernel";
}

/// <summary>Parses <c>journalctl -u earlyoom -o short-iso</c> output. Static and never throws.</summary>
public static class EarlyOomLogParser
{
    private const string Marker = "sending ";
    private const string CommandLineKey = "cmdline \"";

    // journalctl indents the further lines of a message; nothing in them comes from earlyoom's own format.
    private static bool IsContinuation(string line) => line[0] is ' ' or '\t';

    /// <summary>
    /// Kill events in line order. Matches <c>sending SIGTERM|SIGKILL to process PID [uid UID] "NAME": ... [VmRSS N MiB]</c>
    /// (the uid, badness/oom_score and any extra fields are optional or ignored); other lines are skipped.
    /// </summary>
    public static IReadOnlyList<EarlyOomKill> Parse(string? journal)
    {
        var kills = new List<EarlyOomKill>();
        if (string.IsNullOrEmpty(journal)) return kills;
        foreach (var raw in journal.Split('\n'))
        {
            var kill = ParseLine(raw.TrimEnd('\r'));
            if (kill is not null) kills.Add(kill);
        }
        return kills;
    }

    /// <summary>
    /// The last <paramref name="count"/> non-empty lines, with the short-iso "time host unit[pid]: " prefix removed. The
    /// victim's command line, which earlyoom logs since 1.8 (<c>, cmdline "..."</c>), may hold secrets and is cut off, with
    /// its continuation lines if it holds a line break.
    /// </summary>
    public static string LastLines(string? journal, int count)
    {
        if (string.IsNullOrEmpty(journal) || count <= 0) return "";
        var lines = new List<string>();
        var inCommandLine = false;
        foreach (var raw in journal.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || (inCommandLine && IsContinuation(line))) continue;
            var cut = line.IndexOf(CommandLineKey, StringComparison.Ordinal);
            inCommandLine = cut >= 0;
            lines.Add(inCommandLine ? line[..cut].TrimEnd(' ', ',') : line);
        }

        return string.Join('\n', lines.Skip(Math.Max(0, lines.Count - count)).Select(StripPrefix));
    }

    private static string StripPrefix(string line)
    {
        if (!HasIsoTimestamp(line)) return line;
        // "<time> <host> <unit>[<pid>]: <message>"
        var first = line.IndexOf(' ');
        var second = first < 0 ? -1 : line.IndexOf(' ', first + 1);
        var colon = second < 0 ? -1 : line.IndexOf(": ", second + 1, StringComparison.Ordinal);
        return colon < 0 ? line : line[(colon + 2)..];
    }

    private static EarlyOomKill? ParseLine(string line)
    {
        try
        {
            var m = line.IndexOf(Marker, StringComparison.Ordinal);
            if (m < 0 || IsContinuation(line)) return null;
            var p = m + Marker.Length;
            string signal;
            if (string.CompareOrdinal(line, p, "SIGTERM", 0, 7) == 0) signal = "SIGTERM";
            else if (string.CompareOrdinal(line, p, "SIGKILL", 0, 7) == 0) signal = "SIGKILL";
            else return null;
            p += 7;

            const string to = " to process ";
            if (string.CompareOrdinal(line, p, to, 0, to.Length) != 0) return null;
            p += to.Length;
            var s = p;
            while (p < line.Length && char.IsAsciiDigit(line[p])) p++;
            if (p == s || !int.TryParse(line.AsSpan(s, p - s), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)) return null;

            var uid = Uid(line, p);
            var q1 = line.IndexOf('"', p);
            if (q1 < 0) return null;
            var q2 = line.IndexOf('"', q1 + 1);
            if (q2 < 0) return null;
            var name = line[(q1 + 1)..q2];

            return new EarlyOomKill(Timestamp(line), signal, pid, name, Rss(line, q2), uid);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // " uid 1000" right after the pid (optional; older earlyoom versions do not print it).
    private static int? Uid(string line, int p)
    {
        const string key = " uid ";
        if (string.CompareOrdinal(line, p, key, 0, key.Length) != 0) return null;
        p += key.Length;
        var s = p;
        while (p < line.Length && char.IsAsciiDigit(line[p])) p++;
        return p > s && int.TryParse(line.AsSpan(s, p - s), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    private static long? Rss(string line, int from)
    {
        const string key = "VmRSS ";
        var i = line.IndexOf(key, from, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        var s = i;
        while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
        if (i == s || string.CompareOrdinal(line, i, " MiB", 0, 4) != 0) return null;
        return long.TryParse(line.AsSpan(s, i - s), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>The leading short-iso timestamp as written, or null when the line has none.</summary>
    internal static string? TimestampOf(string line) => Timestamp(line);

    private static string? Timestamp(string line)
    {
        if (!HasIsoTimestamp(line)) return null;
        var end = line.IndexOf(' ');
        return end < 0 ? line : line[..end];
    }

    /// <summary>True when the line starts with <c>yyyy-MM-ddTHH:mm:ss</c> (short-iso adds fraction and offset).</summary>
    private static bool HasIsoTimestamp(string line)
    {
        if (line.Length < 19) return false;
        for (var i = 0; i < 19; i++)
        {
            var c = line[i];
            var ok = i switch
            {
                4 or 7 => c == '-',
                10 => c == 'T',
                13 or 16 => c == ':',
                _ => char.IsAsciiDigit(c),
            };
            if (!ok) return false;
        }
        return line.Length == 19 || line[19] is ' ' or '.' or '+' or '-' or 'Z';
    }
}
