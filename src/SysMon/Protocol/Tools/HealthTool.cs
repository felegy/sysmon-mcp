using System.Text.Json;

namespace SysMon.Protocol.Tools;

public sealed class HealthTool(HealthService health) : ITool
{
    public string Name => "health";

    public string Title => "System health";

    public string Description => "Machine health: status (ok, warn, critical), the reasons, free RAM and swap. Call it before heavy parallel work.";

    public string Details =>
        "By default only the status, the reasons, the notes, available RAM, free swap, the last OOM kill and the watched cgroups, each left out when there is nothing to say. detail=true returns every field described here. "
        + "Overall memory health of this machine: status (ok, warn, critical), the reasons, a memory summary and memory pressure. "
        + "Low free swap (below swap_warn) warns only while available RAM is below twice ram_warn; otherwise a note says that it is not counted. "
        + "IO pressure only counts while a disk is congested (disk_queue_depth >= io_queue_min or disk_busy_pct >= io_busy_min); otherwise io_psi_without_disk_activity is true and a note explains it. A moderate IO PSI (avg10 above io_note, below io_full_warn) with a congested disk is only a note; the warning needs avg10 above io_full_warn (default 20). Memory PSI that avg10 still shows after the stalls stopped is not counted when its stall rate over psi_fast_window_s (default 2 s) is below the threshold (psi_memory_*_rate_pct, a note says so). "
        + "Host CPU pressure is a note by default (avg10 at or above cpu_note); it warns only if cpu_warn is set (opt-in) and the sustained avg60 stays at or above it, and never makes the status critical (a note appears when avg10 reaches cpu_note). "
        + "server_rss_mib and server_rss_peak_mib report the memory of this server process itself. "
        + "watched has one entry per cgroup in SYSMON_WATCH_CGROUPS (empty by default), for example the agent user slice: its working set (memory.current minus inactive_file) against memory.high or memory.max, memory.events and memory PSI. A watched cgroup warns at slice_warn (default 90) percent of its limit and goes critical at slice_crit (default 95) percent of memory.max, so the status can be warn or critical while the host itself is fine. A watched cgroup whose memory PSI full avg10 is above psi_full_crit is critical too (stalled; at memory.high with its swap full the kernel throttles it and does not OOM-kill until memory.max), unless its stall_rate_pct since the previous sample is below psi_full_crit. "
        + "Call this first, and before starting heavy parallel work.";

    public string InputSchema => Schemas.HealthInput;

    public string OutputSchema => Schemas.HealthOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (detail, error) = ToolArgs.OptionalBool(args, "detail");
        if (error is not null) return ToolResult.Error(error);
        return ToolResult.Ok(detail ? health.WriteHealth : health.WriteHealthCompact);
    }
}
