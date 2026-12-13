using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol.Tools;

public sealed class ContainersTool(
    MetricsReader reader, ContainerWatcher? watcher, TimeProvider time, Action<TimeSpan>? sleep = null) : ITool
{
    public static readonly TimeSpan SampleWindow = TimeSpan.FromMilliseconds(500);

    private readonly Action<TimeSpan> _sleep = sleep ?? Thread.Sleep;

    public string Name => "containers";

    public string Title => "Container resource usage";

    public string Description =>
        "Per-container memory, CPU, IO, pids and pressure read from cgroup v2 files only (no Docker socket), sorted by current memory (or by sort=cpu or io rate). "
        + "Container names are not available: match the 12-char id with `docker ps --no-trunc` (it is a prefix of the full id). "
        + "Rootless Docker and Podman containers (under user@<uid>.service) are found too. "
        + "Daemon rows (docker.service, containerd.service) cover the daemon processes themselves, not the work of builds; a rootless daemon's id carries the uid, e.g. docker.service@uid1000. "
        + "A BuildKit RUN step shows up as its own kind=build row (id build:<buildid>) only while the step runs; builds are short-lived, so use the peaks tool to see their maxima afterwards. Memory values are in MiB. "
        + "cpu_pct (100 = one core) and io_*_mib_s are rates from the monitor's last two ticks (rate_source monitor) or from two reads 500 ms apart (sampled). "
        + "cpu_max_cores is the CPU limit (cpu.max quota/period, null = unlimited); cpu_nr_throttled and cpu_throttled_s are cumulative throttling counters, and cpu_throttled_pct is the share of the periods of the rate window in which the container was throttled (null when no period elapsed). Throttling is information only and never changes the health status.";

    public string InputSchema => Schemas.ContainersInput;

    public string OutputSchema => Schemas.ContainersOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (limit, error) = ToolArgs.OptionalInt(args, "limit", 20, 1, 50);
        if (error is not null) return ToolResult.Error(error);
        var (sort, sortError) = ToolArgs.OptionalEnum(args, "sort", "memory", "memory", "cpu", "io");
        if (sortError is not null) return ToolResult.Error(sortError);

        var snapshot = reader.Containers();
        var rates = ContainerRates.None;
        if (snapshot.Containers.Count > 0)
        {
            var monitored = watcher?.Tracker.Latest(time.GetUtcNow(), watcher.FreshFor);
            if (monitored is not null && snapshot.Containers.All(c => monitored.ById.ContainsKey(c.Id)))
            {
                rates = monitored;
            }
            else
            {
                (snapshot, rates) = Sampled(snapshot);
            }
        }
        var final = snapshot;
        var finalRates = rates;
        return ToolResult.Ok(w => ContainersPayload.Write(w, final, (int)limit, sort, finalRates));
    }

    // Two reads SampleWindow apart; the rows (and memory values) of the second read are reported.
    private (ContainerSnapshot, ContainerRates) Sampled(ContainerSnapshot first)
    {
        var t1 = time.GetUtcNow();
        _sleep(SampleWindow);
        var second = reader.Containers();
        var window = time.GetUtcNow() - t1;

        var before = new Dictionary<string, ContainerUsage>();
        foreach (var c in first.Containers) before.TryAdd(c.Id, c);
        var byId = new Dictionary<string, ContainerRate>();
        foreach (var c in second.Containers)
            if (before.TryGetValue(c.Id, out var b) && ContainerRate.Between(b, c, window) is { } rate)
                byId[c.Id] = rate;
        return (second, new ContainerRates("sampled", window.TotalMilliseconds, byId));
    }
}
