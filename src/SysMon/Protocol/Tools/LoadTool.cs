using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class LoadTool(MetricsReader reader) : ITool
{
    public string Name => "load";

    public string Title => "Load average";

    public string Description => "Load averages and the number of CPUs.";

    public string Details => "The 1, 5 and 15 minute load averages and the number of CPUs.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.LoadOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (load, cpus) = reader.Load();
        return load is null
            ? ToolResult.Error("loadavg unavailable")
            : ToolResult.Ok(w => LoadPayload.Write(w, load, cpus));
    }
}
