using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class EarlyOomTool(MetricsReader reader, EarlyOomReader earlyOom) : ITool
{
    public string Name => "earlyoom";

    public string Title => "earlyoom and OOM kills";

    public string Description =>
        "Whether the earlyoom service is active, the kernel's lifetime OOM kill counter (kernel_oom_kill_total, since boot), "
        + "the last 10 earlyoom log lines (recent_log) and the earlyoom kills parsed from the last 50 journal lines "
        + "(kills, oldest first, at most 20; kills_in_log counts them). kills covers only the lines the journal returned, "
        + "so older kills are missing; use kernel_oom_kill_total for the total. "
        + "Each kill says who it was: uid and user, ppid and parent (the parent process name), cgroup, unit (the systemd unit) and container_id (matches the containers tool); "
        + "identified_by is live (read from /proc as the kill line arrived), snapshot (matched in the monitor's top-process snapshot) or null (the process was already gone; the other fields are then null except uid and user from the log). Command lines and environments are never read. The journal field says where the log lines came from: following (served from a live journal follower), read (a one-shot read) or unreadable (the journal could not be read, so the empty log fields do not mean there were no kills).";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.EarlyOomOutput;

    public ToolResult Run(JsonElement? args)
    {
        var active = earlyOom.Active();
        var oomTotal = reader.OomKillTotal();
        var log = earlyOom.ReadJournal();
        return ToolResult.Ok(w => EarlyOomPayload.Write(w, active, oomTotal, log.Text, log.Source, earlyOom.Identity));
    }
}
