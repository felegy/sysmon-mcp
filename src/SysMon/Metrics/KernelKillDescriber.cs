namespace SysMon.Metrics;

/// <summary>
/// Turns a <see cref="KernelOomKill"/> into the kill entry the <c>earlyoom</c> tool, the events and the hooks use. The
/// victim is already dead, so nothing is read from /proc: the uid (and its user name from /etc/passwd), the cgroup
/// (<c>task_memcg</c>), its unit and container id, the size and oom_score_adj all come from the kernel's own lines
/// (<c>identified_by</c> is "kernel"). Never reads a command line or environment. For a memcg kill the limit of the cgroup
/// that hit it is read live while that cgroup exists, else taken from <see cref="CgroupLimitCache"/>. Results are kept for
/// the last <see cref="Capacity"/> kills so the limit seen when a kill was new is not lost when the cgroup goes. Thread-safe; never throws.
/// </summary>
public sealed class KernelKillDescriber(MetricsReader reader, CgroupLimitCache? limits = null, DroppedErrors? dropped = null)
{
    public const int Capacity = 100;

    private readonly Lock _gate = new();
    private readonly Dictionary<(int Pid, string? At), EarlyOomKill> _done = [];
    private readonly Queue<(int Pid, string? At)> _order = new();

    public EarlyOomKill Describe(KernelOomKill kill)
    {
        var key = (kill.Pid, kill.At);
        lock (_gate)
            if (_done.TryGetValue(key, out var known) && (known.MemoryMaxMib is not null || kill.Constraint != "memcg"))
                return known;
        var result = Build(kill);
        lock (_gate)
        {
            if (_done.TryAdd(key, result))
            {
                _order.Enqueue(key);
                while (_order.Count > Capacity) _done.Remove(_order.Dequeue());
            }
            else
            {
                _done[key] = result;
            }
        }

        return result;
    }

    private EarlyOomKill Build(KernelOomKill kill)
    {
        try
        {
            var cgroup = kill.TaskMemcg ?? kill.Memcg;
            string? user = null;
            if (kill.Uid is { } uid) user = reader.UserName(uid);
            var identity = new KillIdentity(kill.Uid, user, null, null, cgroup, CgroupParser.Unit(cgroup),
                CgroupParser.ContainerIdOf(cgroup), "kernel");

            long? maxMib = null;
            if (kill.Constraint == "memcg" && kill.Memcg is { } memcg)
            {
                var max = reader.CgroupMemoryMax(memcg) ?? limits?.Get(memcg)?.MaxBytes;
                if (max is { } bytes) maxMib = bytes / (1024 * 1024);
            }

            return new EarlyOomKill(kill.At, "SIGKILL", kill.Pid, kill.Name, kill.RssMib, kill.Uid, identity,
                EarlyOomKill.KernelKiller, kill.Constraint, kill.Memcg, maxMib, kill.OomScoreAdj);
        }
        catch (Exception e)
        {
            dropped?.Report("kernel_kill_identity", e);
            return new EarlyOomKill(kill.At, "SIGKILL", kill.Pid, kill.Name, kill.RssMib, kill.Uid, null, EarlyOomKill.KernelKiller,
                kill.Constraint, kill.Memcg, null, kill.OomScoreAdj);
        }
    }
}
