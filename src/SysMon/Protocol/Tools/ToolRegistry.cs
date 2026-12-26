using SysMon.Events;
using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Protocol.Tools;

/// <param name="tools">Every tool that can be called.</param>
/// <param name="listed">The names to advertise in tools/list (SYSMON_TOOLS); null lists all. It saves context, it is no access control.</param>
public sealed class ToolRegistry(IReadOnlyList<ITool> tools, IReadOnlyList<string>? listed = null)
{
    /// <summary>The names of the tools of <see cref="Create"/>, in their fixed order (checked by a test).</summary>
    public static readonly IReadOnlyList<string> Names =
        ["health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks", "disk", "containers", "events", DescribeTool.ToolName];

    public IReadOnlyList<ITool> Tools { get; } = tools;

    /// <summary>The tools of tools/list. <c>describe</c> is always among them: it explains the others.</summary>
    public IReadOnlyList<ITool> Listed { get; } =
        listed is null ? tools : [.. tools.Where(t => t.Name == DescribeTool.ToolName || listed.Contains(t.Name))];

    public ITool? Find(string name)
    {
        foreach (var t in Tools)
            if (t.Name == name) return t;
        return null;
    }

    /// <summary>The sysmon tools in their fixed order. <paramref name="monitor"/> is null outside server mode. <paramref name="sleep"/> is the pause of the sampled container rates (tests inject one). <paramref name="events"/> is the event history (an in-memory one when null).</summary>
    public static ToolRegistry Create(
        MetricsReader reader, EarlyOomReader earlyOom, HealthService health, HealthMonitor? monitor, TimeProvider time,
        Action<TimeSpan>? sleep = null, EventStore? events = null, IReadOnlyList<string>? listed = null)
    {
        List<ITool> tools =
        [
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
            new EventsTool(events ?? new EventStore(null, time)),
        ];
        tools.Add(new DescribeTool([.. tools]));
        return new ToolRegistry(tools, listed);
    }
}
