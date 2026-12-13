using System.Text.Json;
using SysMon.Events;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class EventsTool(EventStore store) : ITool
{
    public string Name => "events";

    public string Title => "Event history";

    public string Description =>
        "Recorded events, newest first: every effective health status change (kind status: from, to, reasons), the service lifecycle (kind service: service.action start or stop, service.version, to = the effective status then; a start is recorded with the first assessed status, a stop at a graceful shutdown) and every new OOM kill, by earlyoom or by the kernel OOM killer "
        + "(kind kill: killer, signal, pid, name, rss_mib, uid, user, ppid, parent, cgroup, unit, container_id, identified_by, and for kernel kills constraint, memcg, memory_max_mib, oom_score_adj, as in the earlyoom tool). "
        + "Each event has a snapshot of the moment: available RAM and free swap, memory PSI some and full, IO PSI full and CPU PSI some (avg10), "
        + "the top 5 processes by RSS and the top 5 containers by memory with their CPU and IO rates, and the watched cgroups (SYSMON_WATCH_CGROUPS: name, working_set_mib, pct_of_limit). Command lines and environments are never stored. "
        + "Events are kept for retention_s (48 h) and, when persistent is true, survive a restart of the service; with persistent false they are in memory only. "
        + "At most 60 events per minute are recorded; dropped counts the ones discarded just before an event and dropped_total all of them. "
        + "Arguments: window_s (look-back, default 86400, at most the retention), kind (status, kill, service or all) and limit (default 50, at most 500).";

    public string InputSchema => Schemas.EventsInput;

    public string OutputSchema => Schemas.EventsOutput;

    public ToolResult Run(JsonElement? args)
    {
        var retention = (long)store.Retention.TotalSeconds;
        var (window, e1) = ToolArgs.OptionalInt(args, "window_s", Math.Min(86400, retention), 1, retention);
        if (e1 is not null) return ToolResult.Error(e1);
        var (kind, e2) = ToolArgs.OptionalEnum(args, "kind", "all", "status", "kill", "service", "all");
        if (e2 is not null) return ToolResult.Error(e2);
        var (limit, e3) = ToolArgs.OptionalInt(args, "limit", 50, 1, 500);
        if (e3 is not null) return ToolResult.Error(e3);

        var events = store.Query(TimeSpan.FromSeconds(window), kind == "all" ? null : kind, (int)limit);
        var persistent = store.Persistent;
        var dropped = store.DroppedTotal;
        return ToolResult.Ok(w => EventsPayload.Write(w, persistent, retention, events, dropped));
    }
}
