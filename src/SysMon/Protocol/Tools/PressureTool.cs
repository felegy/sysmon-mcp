using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class PressureTool(MetricsReader reader) : ITool
{
    public string Name => "pressure";

    public string Title => "Pressure stall information";

    public string Description => "Linux PSI (stall times) for cpu, memory and io.";

    public string Details =>
        "Linux PSI (pressure stall information) for cpu, memory and io: some/full averages over 10, 60 and 300 seconds.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.PressureOutput;

    public ToolResult Run(JsonElement? args)
    {
        var pressure = reader.Pressure();
        return ToolResult.Ok(w => PsiPayload.WritePressure(w, pressure));
    }
}
