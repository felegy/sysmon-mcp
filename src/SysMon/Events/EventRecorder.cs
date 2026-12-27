using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Events;

/// <summary>
/// Turns a health status change (<see cref="OnStatusChange"/>, monitor thread) or a new OOM kill, earlyoom's or the kernel's (<see cref="OnKill"/>,
/// journal follower thread) into a stored event with a snapshot of the host. The snapshot reuses what the monitor already
/// has (the last sample, the container rates of its last two observations); only the top-process scan reads /proc, and only
/// when an event is actually recorded. Never reads a command line or environment. Never throws.
/// </summary>
public sealed class EventRecorder(
    EventStore store, MetricsReader reader, Func<Sample?> latestSample, ContainerRateTracker? containers,
    KillIdentifier? identifier, TimeProvider time, DroppedErrors? dropped = null)
{
    public const int TopN = 5;

    public void OnStatusChange(HealthChange change)
    {
        try
        {
            var reasons = HealthReasons.Combine(change.To, change.Snapshot.Raw, change.Snapshot.Effective, change.Snapshot.HeldAdvice);
            store.Record(() => new SysEvent(time.GetUtcNow(), SysEvent.StatusKind, change.From.ToWire(), change.To.ToWire(),
                reasons, null, Snapshot(change.Snapshot.Sample)), e => dropped?.Report("status_event", e));
        }
        catch (Exception e)
        {
            // an event is best effort and must not disturb the monitor
            dropped?.Report("status_event", e);
        }
    }

    /// <summary>
    /// The service has its first assessed status: records "start" with the version and that effective status (<c>To</c>).
    /// Recording at the first sample, not at process start, gives the event a real status; the cost is that a process that
    /// never gets a sample records no start.
    /// </summary>
    public void OnServiceStart(HealthSnapshot first) => RecordService(SysEvent.StartAction, first.Effective.ToWire(), first.Sample);

    /// <summary>A graceful shutdown: records "stop" with the last effective status (null when no sample was ever taken).</summary>
    public void OnServiceStop(HealthSnapshot? last) => RecordService(SysEvent.StopAction, last?.Effective.ToWire(), last?.Sample);

    private void RecordService(string action, string? status, Sample? sample)
    {
        try
        {
            store.Record(() => new SysEvent(time.GetUtcNow(), SysEvent.ServiceKind, null, status, null, null, Snapshot(sample),
                Service: new EventService(action, AppInfo.Version)), e => dropped?.Report("service_event", e));
        }
        catch (Exception e)
        {
            // an event is best effort
            dropped?.Report("service_event", e);
        }
    }

    /// <summary>
    /// Call after <see cref="KillIdentifier.Record"/> so the victim is already identified (a kernel kill carries its own identity).
    /// A kill that is already stored is not stored again; only its signal is brought up to date.
    /// </summary>
    public void OnKill(EarlyOomKill kill)
    {
        try
        {
            if (store.UpdateKill(kill.Pid, kill.At, kill.Signal)) return;
            var id = kill.Identity ?? identifier?.Resolve(kill);
            store.Record(() => new SysEvent(time.GetUtcNow(), SysEvent.KillKind, null, null, null,
                new EventKill(kill.At, kill.Signal, kill.Pid, kill.Name, kill.RssMib, id?.Uid ?? kill.Uid, id?.User, id?.Ppid,
                    id?.Parent, id?.Cgroup, id?.Unit, id?.ContainerId, id?.IdentifiedBy, kill.Killer, kill.Constraint, kill.Memcg,
                    kill.MemoryMaxMib, kill.OomScoreAdj),
                Snapshot(latestSample())), e => dropped?.Report("kill_event", e));
        }
        catch (Exception e)
        {
            // an event is best effort and must not disturb the journal follower
            dropped?.Report("kill_event", e);
        }
    }

    private EventSnapshot Snapshot(Sample? s)
    {
        var processes = new List<EventProcess>();
        try
        {
            foreach (var p in reader.TopMemoryProcesses(TopN))
                processes.Add(new EventProcess(p.Pid, p.Name, p.Uid, p.RssBytes / (1024 * 1024), p.ContainerId, CgroupParser.Unit(p.Cgroup)));
        }
        catch (Exception e)
        {
            // the scalar part of the snapshot is still useful
            dropped?.Report("top_processes", e);
        }

        var rows = new List<EventContainer>();
        if (containers is not null)
        {
            foreach (var (row, rate) in containers.Top(TopN, time.GetUtcNow(), TimeSpan.FromSeconds(30)))
                rows.Add(new EventContainer(row.Id, row.Kind, row.MemoryCurrentBytes is { } m ? m / (1024.0 * 1024) : null,
                    rate?.CpuPct, rate?.ReadMibPerSec, rate?.WriteMibPerSec,
                    row.MemoryAnonBytes is { } an ? an / (1024.0 * 1024) : null, row.MemoryFileBytes is { } fl ? fl / (1024.0 * 1024) : null,
                    rate?.CpuThrottledPct));
        }

        return new EventSnapshot(s?.Memory?.AvailablePct, s?.Memory?.SwapFreePct, s?.MemoryPressure?.Some?.Avg10,
            s?.MemoryPressure?.Full?.Avg10, s?.IoPressure?.Full?.Avg10, s?.CpuPressure?.Some?.Avg10, processes, rows,
            s?.Watched.Where(w => w.Present).Select(w => new EventWatched(w.Name, w.WorkingSetBytes / (1024.0 * 1024), w.PctOfLimit)).ToList());
    }
}
