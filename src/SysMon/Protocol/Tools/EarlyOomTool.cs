using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class EarlyOomTool(MetricsReader reader, EarlyOomReader earlyOom) : ITool
{
    public string Name => "earlyoom";

    public string Title => "earlyoom and OOM kills";

    public string Description =>
        "Whether the earlyoom service is active, the kernel's total OOM kill count and the recent earlyoom log lines.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.EarlyOomOutput;

    public ToolResult Run(JsonElement? args)
    {
        var active = earlyOom.Active();
        var kills = reader.OomKillTotal();
        var log = earlyOom.RecentLog();
        return ToolResult.Ok(w => EarlyOomPayload.Write(w, active, kills, log));
    }
}
