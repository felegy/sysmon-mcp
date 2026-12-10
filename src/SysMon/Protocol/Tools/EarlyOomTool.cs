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
        + "so older kills are missing; use kernel_oom_kill_total for the total. Journal fields may be empty when the journal is unreadable.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.EarlyOomOutput;

    public ToolResult Run(JsonElement? args)
    {
        var active = earlyOom.Active();
        var oomTotal = reader.OomKillTotal();
        var log = earlyOom.Journal();
        return ToolResult.Ok(w => EarlyOomPayload.Write(w, active, oomTotal, log));
    }
}
