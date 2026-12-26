using System.Text.Json;
using SysMon.Metrics;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class DiskTool(MetricsReader reader) : ITool
{
    public string Name => "disk";

    public string Title => "Disk space";

    public string Description => "Free space and inodes of the writable filesystems.";

    public string Details =>
        "Free space and inodes of the writable real filesystems (rw ext4/xfs/btrfs/...; read-only and virtual filesystems are skipped). visible:false means the service cannot see that filesystem.";

    public string InputSchema => Schemas.NoArgs;

    public string OutputSchema => Schemas.DiskOutput;

    public ToolResult Run(JsonElement? args)
    {
        var mounts = reader.Disks();
        return ToolResult.Ok(w => DiskPayload.Write(w, mounts));
    }
}
