using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class EarlyOomTool(MetricsReader reader, EarlyOomReader earlyOom) : ITool
{
    public string Name => "earlyoom";

    public string Title => "earlyoom and OOM kills";

    public string Description => "Recent OOM kills by earlyoom and the kernel: victim, container and cause. Use it when a process died unexpectedly (exit 137).";

    public string Details =>
        "Whether the earlyoom service is active, the kernel's lifetime OOM kill counter (kernel_oom_kill_total, since boot), "
        + "the last 10 earlyoom log lines (recent_log, without the command line of the victim) and the earlyoom kills parsed from the last 50 journal lines "
        + "(kills, oldest first, at most 20; kills_in_log counts them). kills covers only the lines the journal returned, "
        + "so older kills are missing; use kernel_oom_kill_total for the total. "
        + "kills also lists the kills of the kernel OOM killer (killer kernel, read from the kernel journal; killer earlyoom otherwise): "
        + "constraint is memcg (the victim's cgroup, usually a container, hit its own memory limit: memcg is that cgroup and memory_max_mib its limit, null if unknown) or global (the machine ran out of memory), null if unknown; oom_score_adj is the victim's. "
        + "Each kill says who it was: uid and user, ppid and parent (the parent process name), cgroup, unit (the systemd unit) and container_id (matches the containers tool); "
        + "identified_by is live (read from /proc as the kill line arrived), snapshot (matched in the monitor's top-process snapshot), kernel (a kernel kill: taken from the kernel's own lines, the cgroup is the victim's) or null (the process was already gone; the other fields are then null except uid and user from the log). Command lines and environments are never read. The journal field says where the log lines came from: following (served from a live journal follower), read (a one-shot read) unreadable (the journal could not be read, so the empty log fields do not mean there were no kills) or absent (the machine has no journal). kernel_journal says the same for the kernel kills (following, read, unreadable or absent).";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.EarlyOomOutput;

    public ToolResult Run(JsonElement? args)
    {
        var active = earlyOom.Active();
        var oomTotal = reader.OomKillTotal();
        var log = earlyOom.ReadJournal();
        var (kernelKills, kernelSource) = earlyOom.KernelKills();
        return ToolResult.Ok(w => EarlyOomPayload.Write(w, active, oomTotal, log.Text, log.Source, earlyOom.Identity, kernelKills, kernelSource));
    }
}
