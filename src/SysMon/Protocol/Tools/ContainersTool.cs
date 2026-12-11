using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class ContainersTool(MetricsReader reader) : ITool
{
    public string Name => "containers";

    public string Title => "Container resource usage";

    public string Description =>
        "Per-container memory, CPU, IO, pids and pressure read from cgroup v2 files only (no Docker socket), sorted by current memory. "
        + "Container names are not available: match the 12-char id with `docker ps --no-trunc` (it is a prefix of the full id). "
        + "A daemon row (docker.service) covers work that runs in the daemon, such as BuildKit builds. Memory values are in MiB.";

    public string InputSchema => Schemas.ContainersInput;

    public string OutputSchema => Schemas.ContainersOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (limit, error) = ToolArgs.OptionalInt(args, "limit", 20, 1, 50);
        if (error is not null) return ToolResult.Error(error);
        var snapshot = reader.Containers();
        return ToolResult.Ok(w => ContainersPayload.Write(w, snapshot, (int)limit));
    }
}
