using System.Text.Json;

namespace SysMon.Protocol.Tools;

public sealed class HealthTool(HealthService health) : ITool
{
    public string Name => "health";

    public string Title => "System health";

    public string Description =>
        "Overall memory health of this machine: status (ok, warn, critical), the reasons, a memory summary and memory pressure. "
        + "Call this first, and before starting heavy parallel work.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.HealthOutput;

    public ToolResult Run(JsonElement? args) => ToolResult.Ok(health.WriteHealth);
}
