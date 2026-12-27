namespace SysMon.Metrics;

/// <summary>
/// Joins the log lines of one earlyoom kill. earlyoom sends SIGTERM first and SIGKILL when the process does not go away,
/// and it can pick the same process again; it logs a line each time. A line with the pid and name (and uid, when both
/// have one) of an earlier line at most <see cref="Window"/> before it belongs to the same kill. The kill keeps the time
/// of its first line, which is its key everywhere (identity, stored event, <c>last_kill_at</c>), and reports the last
/// signal, except that SIGKILL stays once it was sent. A line without a timestamp is always a kill of its own.
/// Not thread-safe.
/// </summary>
internal sealed class KillMerger
{
    /// <summary>
    /// The longest gap between two lines of one kill, counted from the previous line, so a process that hangs and is
    /// signalled again and again stays one kill. Short, because a pid can be used again.
    /// </summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly List<(EarlyOomKill Kill, DateTimeOffset? LastLine)> _kills = [];

    /// <summary>The kills in the order of their first lines.</summary>
    public IEnumerable<EarlyOomKill> Kills => _kills.Select(k => k.Kill);

    /// <summary>Adds the kill of one line. Returns the whole kill, and whether the line began a new one.</summary>
    public (EarlyOomKill Kill, bool IsNew) Add(EarlyOomKill line)
    {
        DateTimeOffset? at = Hooks.HookDecider.TryParseAt(line.At, out var t) ? t : null;
        if (at is not null)
        {
            for (var i = _kills.Count - 1; i >= 0; i--)
            {
                var (kill, last) = _kills[i];
                if (!SameProcess(kill, line) || last is not { } l || (at.Value - l).Duration() > Window) continue;
                var merged = kill with
                {
                    Signal = kill.Signal == "SIGKILL" ? kill.Signal : line.Signal,
                    RssMib = kill.RssMib ?? line.RssMib,
                    Uid = kill.Uid ?? line.Uid,
                };
                _kills[i] = (merged, at);
                return (merged, false);
            }
        }

        _kills.Add((line, at));
        return (line, true);
    }

    /// <summary>Forgets the oldest kills beyond <paramref name="count"/>.</summary>
    public void KeepNewest(int count)
    {
        if (_kills.Count > count) _kills.RemoveRange(0, _kills.Count - count);
    }

    private static bool SameProcess(EarlyOomKill a, EarlyOomKill b) =>
        a.Pid == b.Pid && string.Equals(a.Name, b.Name, StringComparison.Ordinal)
        && (a.Uid is null || b.Uid is null || a.Uid == b.Uid);
}
