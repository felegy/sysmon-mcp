namespace SysMon.Metrics;

public sealed class EarlyOomReader(CommandRunner runner)
{
    private static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JournalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Output of <c>systemctl is-active earlyoom</c> ("active", "inactive", ...; also on a non-zero exit), or "unknown"
    /// when systemctl cannot be run at all (a container without systemd).
    /// </summary>
    public string Active()
    {
        var r = runner.Run("systemctl", ["is-active", "earlyoom"], SystemctlTimeout);
        return !r.NotRun && r.Output.Length > 0 ? r.Output : "unknown";
    }

    /// <summary>Last 10 earlyoom journal lines; empty if the journal is not readable.</summary>
    public string RecentLog()
    {
        var r = runner.Run("journalctl", ["-u", "earlyoom", "-n", "10", "--no-pager", "-o", "cat"], JournalTimeout);
        return r.Ok ? r.Output : "";
    }
}
