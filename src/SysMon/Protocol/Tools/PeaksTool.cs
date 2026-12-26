using System.Text.Json;
using SysMon.Monitor;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class PeaksTool(HealthMonitor? monitor, TimeProvider time) : ITool
{
    public string Name => "peaks";

    public string Title => "Recent peaks";

    public string Description => "Worst values of the last window_s seconds, also of containers that are already gone.";

    public string Details =>
        "Worst values the monitor saw in a recent window: minimum available RAM, minimum free swap, maximum memory PSI, "
        + "kernel OOM kills, the largest memory of this server itself (max_server_rss_mib), status transitions with timestamps and the top containers by peak memory (and peak CPU %); containers with kernel OOM kills in the window are always listed, even if small. "
        + "watched lists the maxima of each cgroup in SYSMON_WATCH_CGROUPS (working set, percent of its limit, memory PSI some avg10, OOM kills inside it).";

    public string InputSchema => Schemas.PeaksInput;

    public string OutputSchema => Schemas.PeaksOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (window, error) = ToolArgs.OptionalInt(args, "window_s", 300, 1, 3600);
        if (error is not null) return ToolResult.Error(error);
        if (monitor is null) return ToolResult.Error("monitor not running (peaks are recorded only in server mode)");

        var summary = monitor.Peaks.Summarize(TimeSpan.FromSeconds(window), time.GetUtcNow());
        return ToolResult.Ok(w => PeaksPayload.Write(w, summary));
    }
}
