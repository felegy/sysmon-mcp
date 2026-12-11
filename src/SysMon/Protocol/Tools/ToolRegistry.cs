using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Protocol.Tools;

public sealed class ToolRegistry(IReadOnlyList<ITool> tools)
{
    public IReadOnlyList<ITool> Tools { get; } = tools;

    public ITool? Find(string name)
    {
        foreach (var t in Tools)
            if (t.Name == name) return t;
        return null;
    }

    /// <summary>The ten sysmon tools in their fixed order. <paramref name="monitor"/> is null outside server mode. <paramref name="sleep"/> is the pause of the sampled container rates (tests inject one).</summary>
    public static ToolRegistry Create(
        MetricsReader reader, EarlyOomReader earlyOom, HealthService health, HealthMonitor? monitor, TimeProvider time,
        Action<TimeSpan>? sleep = null) =>
        new([
            new HealthTool(health),
            new MemoryTool(reader),
            new PressureTool(reader),
            new ZramTool(reader),
            new LoadTool(reader),
            new TopMemoryProcessesTool(reader),
            new EarlyOomTool(reader, earlyOom),
            new PeaksTool(monitor, time),
            new DiskTool(reader),
            new ContainersTool(reader, monitor?.Containers, time, sleep),
        ]);
}
