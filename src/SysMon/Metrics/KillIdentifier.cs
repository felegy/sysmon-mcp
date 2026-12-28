namespace SysMon.Metrics;

/// <summary>
/// Works out who an earlyoom victim was, without ever reading cmdline or environ (only status, cgroup, the parent's comm
/// and /etc/passwd).
/// <list type="bullet">
/// <item>Live: <see cref="Record"/> is called by the journal follower for a new kill line and reads /proc/&lt;pid&gt; at once;
/// a pid whose uid (or, without a uid in the log, name) differs from the log line was reused and is skipped.</item>
/// <item>Snapshot: while the effective health status is not ok the monitor calls <see cref="Snapshot"/> every tick, which
/// keeps the top <see cref="SnapshotSize"/> processes by RSS; a victim that is already gone is looked up there (same pid
/// and name, same uid when both are known, snapshot not older than <see cref="SnapshotMaxAge"/>).</item>
/// </list>
/// Results are kept in a map of the last <see cref="Capacity"/> kills, keyed by pid and the journal timestamp text.
/// Thread-safe; never throws.
/// </summary>
public sealed class KillIdentifier(MetricsReader reader, TimeProvider time, DroppedErrors? dropped = null)
{
    public const int Capacity = 100;
    public const int SnapshotSize = 20;
    public static readonly TimeSpan SnapshotMaxAge = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<(int Pid, string At), KillIdentity> _map = new();
    private readonly Queue<(int Pid, string At)> _order = new();
    private IReadOnlyList<ProcessMem> _snapshot = [];
    private DateTimeOffset? _snapshotAt;

    /// <summary>When the top-process snapshot was last taken; null if never.</summary>
    public DateTimeOffset? SnapshotAt
    {
        get { lock (_gate) return _snapshotAt; }
    }

    public int Count
    {
        get { lock (_gate) return _map.Count; }
    }

    /// <summary>Takes the top-process snapshot (status, cgroup and parent comm of the 20 largest processes).</summary>
    public void Snapshot(DateTimeOffset at)
    {
        try
        {
            var top = reader.TopMemoryProcesses(SnapshotSize, withParent: true);
            lock (_gate)
            {
                _snapshot = top;
                _snapshotAt = at;
            }
        }
        catch (Exception e)
        {
            // best effort: the snapshot only improves kill reports
            dropped?.Report("process_snapshot", e);
        }
    }

    /// <summary>Identifies a new kill and remembers the result. Does nothing for a kill without a timestamp.</summary>
    public void Record(EarlyOomKill kill)
    {
        try
        {
            if (kill.At is not { } at) return;
            var identity = Identify(kill);
            lock (_gate)
            {
                var key = (kill.Pid, at);
                if (_map.ContainsKey(key)) return;
                _map[key] = identity;
                _order.Enqueue(key);
                while (_order.Count > Capacity) _map.Remove(_order.Dequeue());
            }
        }
        catch (Exception e)
        {
            // never disturb the journal follower
            dropped?.Report("kill_identity", e);
        }
    }

    /// <summary>
    /// The identity recorded for a kill, or one with only the uid and user of the log line (identified_by null) when none was
    /// recorded (a kill from before the server followed the journal, or after a restart).
    /// </summary>
    public KillIdentity Resolve(EarlyOomKill kill)
    {
        try
        {
            if (kill.At is { } at)
                lock (_gate)
                    if (_map.TryGetValue((kill.Pid, at), out var known)) return known;
            return FromLog(kill);
        }
        catch (Exception e)
        {
            dropped?.Report("kill_lookup", e);
            return KillIdentity.Unknown;
        }
    }

    private KillIdentity Identify(EarlyOomKill kill)
    {
        var live = reader.ReadProcess(kill.Pid);
        if (live is not null && Matches(live, kill)) return From(live, kill, "live");

        ProcessMem? snap = null;
        lock (_gate)
        {
            if (_snapshotAt is { } at && time.GetUtcNow() - at <= SnapshotMaxAge)
                snap = _snapshot.FirstOrDefault(p => p.Pid == kill.Pid && Matches(p, kill));
        }
        return snap is not null ? From(snap, kill, "snapshot") : FromLog(kill);
    }

    // Same process as the log line? The uid decides when both sides have one, else the name (comm).
    private static bool Matches(ProcessMem p, EarlyOomKill kill) =>
        kill.Uid is { } want && p.Uid is { } have
            ? want == have
            : string.Equals(p.Name, kill.Name, StringComparison.Ordinal);

    private KillIdentity From(ProcessMem p, EarlyOomKill kill, string by)
    {
        var uid = p.Uid ?? kill.Uid;
        return new KillIdentity(uid, uid is { } u ? reader.UserName(u) : null, p.Ppid, p.Parent, p.Cgroup,
            CgroupParser.Unit(p.Cgroup), p.ContainerId, by);
    }

    private KillIdentity FromLog(EarlyOomKill kill) =>
        kill.Uid is { } u ? KillIdentity.Unknown with { Uid = u, User = reader.UserName(u) } : KillIdentity.Unknown;
}
