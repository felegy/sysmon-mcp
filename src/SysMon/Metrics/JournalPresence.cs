namespace SysMon.Metrics;

/// <summary>Whether the machine has a systemd journal at all (journald's runtime or persistent store or its runtime directory).</summary>
public static class JournalPresence
{
    private static readonly string[] Paths = ["run/log/journal", "var/log/journal", "run/systemd/journal"];

    /// <summary>
    /// False only when none of the journal directories exists, so a <c>journalctl -f</c> that stays silent there is not
    /// reported as following. A null <paramref name="fs"/> (unknown) counts as present.
    /// </summary>
    public static bool Exists(ProcFs? fs)
    {
        if (fs is null) return true;
        foreach (var p in Paths)
            if (fs.DirectoryExists(p)) return true;
        return false;
    }
}
