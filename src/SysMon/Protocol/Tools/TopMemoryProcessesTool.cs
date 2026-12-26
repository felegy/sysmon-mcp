using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class TopMemoryProcessesTool(MetricsReader reader) : ITool
{
    public string Name => "top_memory_processes";

    public string Title => "Top memory processes";

    public string Description => "The processes with the largest resident memory, with their container id.";

    public string Details =>
        "The processes with the largest resident memory (RSS), with their cgroup and container id when known: the 12-char container id, "
        + "or build:<buildid> for a BuildKit RUN step; both match the id in the containers tool.";

    public string InputSchema => Schemas.TopInput;

    public string OutputSchema => Schemas.TopOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (n, error) = ToolArgs.OptionalInt(args, "n", 10, 1, 50);
        if (error is not null) return ToolResult.Error(error);
        var processes = reader.TopMemoryProcesses((int)n);
        return ToolResult.Ok(w => TopProcessesPayload.Write(w, processes));
    }
}
