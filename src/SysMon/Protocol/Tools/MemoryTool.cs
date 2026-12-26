using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class MemoryTool(MetricsReader reader) : ITool
{
    public string Name => "memory";

    public string Title => "Memory";

    public string Description => "RAM and swap in MiB and percent.";

    public string Details => "RAM and swap: totals, available/free amounts in MiB and as percentages.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.MemoryOutput;

    public ToolResult Run(JsonElement? args) =>
        reader.Memory() is { } mem
            ? ToolResult.Ok(w => MemoryPayload.Write(w, mem))
            : ToolResult.Error("meminfo unavailable");
}
