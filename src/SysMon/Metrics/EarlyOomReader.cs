namespace SysMon.Metrics;

public sealed class EarlyOomReader(CommandRunner runner, ProcFs? fs = null)
{
    private static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JournalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The states <c>systemctl is-active</c> prints (systemctl(1)); anything else is a diagnostic.</summary>
    private static readonly HashSet<string> UnitStates =
        ["active", "reloading", "inactive", "failed", "activating", "deactivating", "maintenance", "refreshing"];

    /// <summary>
    /// The unit state from <c>systemctl is-active earlyoom</c>. When systemctl gives no unit state (it cannot run, it
    /// times out, or it cannot reach the service manager, e.g. D-Bus refusing a DynamicUser client), falls back to
    /// /proc: "active" if an <c>earlyoom</c> process is visible, otherwise "unknown". Never returns error text.
    /// </summary>
    public string Active()
    {
        var r = runner.Run("systemctl", ["is-active", "earlyoom"], SystemctlTimeout);
        if (!r.NotRun)
        {
            var state = r.Output.Trim();
            if (UnitStates.Contains(state)) return state;
        }
        return EarlyOomProcessVisible() ? "active" : "unknown";
    }

    private bool EarlyOomProcessVisible()
    {
        if (fs is null) return false;
        foreach (var pid in fs.Pids())
        {
            if (fs.ReadText($"proc/{pid}/comm")?.Trim() == "earlyoom") return true;
        }
        return false;
    }

    /// <summary>Last 50 earlyoom journal lines (short-iso); empty if the journal is not readable.</summary>
    public string Journal()
    {
        var r = runner.Run("journalctl", ["-u", "earlyoom", "-n", "50", "--no-pager", "-o", "short-iso"], JournalTimeout);
        return r.Ok ? r.Output : "";
    }
}
