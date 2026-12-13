namespace SysMon.Metrics;

/// <summary>The journal text and where it came from: <c>following</c>, <c>read</c>, <c>unreadable</c> or <c>absent</c>.</summary>
public readonly record struct JournalRead(string Text, string Source);

public sealed class EarlyOomReader(
    CommandRunner runner, ProcFs? fs = null, TimeProvider? time = null, EarlyOomJournalFollower? follower = null,
    KillIdentifier? identifier = null, KernelOomReader? kernel = null, KernelKillDescriber? describer = null)
{
    /// <summary>Served from the live <c>journalctl -f</c> follower.</summary>
    public const string Following = "following";

    /// <summary>One-shot <c>journalctl</c> read succeeded.</summary>
    public const string Read = "read";

    /// <summary>The machine has no systemd journal (no journald store or runtime directory).</summary>
    public const string Absent = "absent";

    /// <summary>Neither the follower nor the one-shot read could read the journal.</summary>
    public const string Unreadable = "unreadable";

    private static readonly TimeSpan SystemctlTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan JournalTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a successful journal read is reused. Kills are rare; the hooks poll every few seconds.</summary>
    public static readonly TimeSpan JournalCacheTtl = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a failed read (timeout, journal unreadable) is reused: just long enough that callers queued behind the
    /// failing read share its outcome instead of each starting another 5 s child, short enough that a transient
    /// failure does not hide kills.
    /// </summary>
    public static readonly TimeSpan JournalFailureTtl = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _journalGate = new();
    private JournalRead _journal = new("", Unreadable);
    private DateTimeOffset _journalTtlEnd = DateTimeOffset.MinValue; // until when _journal is reused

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

    /// <summary>Who a kill was (uid, user, parent, cgroup, unit, container); null when no identifier is configured.</summary>
    public KillIdentity? Identity(EarlyOomKill kill) => identifier?.Resolve(kill);

    /// <summary>
    /// The kernel OOM kills of this boot as kill entries (oldest first) and where they came from (following, read,
    /// unreadable or absent); unreadable without a kernel reader.
    /// </summary>
    public (IReadOnlyList<EarlyOomKill> Kills, string Source) KernelKills()
    {
        if (kernel is null) return ([], Unreadable);
        var r = kernel.Read();
        return (describer is null ? [] : [.. r.Kills.Select(describer.Describe)], r.Source);
    }

    /// <summary>The text of <see cref="ReadJournal"/>; empty if the journal is not readable.</summary>
    public string Journal() => ReadJournal().Text;

    /// <summary>
    /// Last 50 earlyoom journal lines (short-iso) and their source (<see cref="Absent"/> without any journal). While the follower is alive they come from its
    /// buffer at once (<see cref="Following"/>, possibly zero lines) and no child is started. Otherwise a single-flight
    /// one-shot read: at most one journalctl child runs at a time (it shares the service's memory cgroup, and its page
    /// cache counts against the limit); concurrent callers wait on the gate and then reuse the result the first one
    /// stored. A successful read is reused for <see cref="JournalCacheTtl"/>, a failed one for <see cref="JournalFailureTtl"/>.
    /// </summary>
    public JournalRead ReadJournal()
    {
        if (!JournalPresence.Exists(fs)) return new JournalRead("", Absent);
        if (follower is not null && follower.TryGetLines(out var followed)) return new JournalRead(followed, Following);

        lock (_journalGate)
        {
            if (_time.GetUtcNow() < _journalTtlEnd) return _journal;
            var r = runner.Run("journalctl", ["-u", "earlyoom", "-n", "50", "--no-pager", "-o", "short-iso"], JournalTimeout);
            // Without journal access journalctl exits 0 with "-- No entries --" and only a stderr notice.
            var readable = r.Ok && !JournalAccess.IsDenied(r.Stderr);
            var absent = !r.Ok && r.NotRun && r.Output.Contains("No such file or directory", StringComparison.Ordinal);
            _journal = readable ? new JournalRead(r.Output, Read) : new JournalRead("", absent ? Absent : Unreadable);
            // Stamped after the read, so callers that queued behind a slow read still share its result.
            _journalTtlEnd = _time.GetUtcNow() + (readable ? JournalCacheTtl : JournalFailureTtl);
            return _journal;
        }
    }
}
