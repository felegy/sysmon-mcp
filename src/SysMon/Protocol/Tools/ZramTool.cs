using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class ZramTool(MetricsReader reader) : ITool
{
    public string Name => "zram";

    public string Title => "zram devices";

    public string Description => "zram devices: size, stored data, RAM used, compression ratio.";

    public string Details => "Per-device zram statistics: size, stored and compressed data, RAM used and compression ratio.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.ZramOutput;

    public ToolResult Run(JsonElement? args)
    {
        var devices = reader.Zram();
        return ToolResult.Ok(w => ZramPayload.Write(w, devices));
    }
}
