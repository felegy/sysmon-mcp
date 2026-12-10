using SysMon.Metrics;

namespace SysMon.Monitor;

public sealed class Sampler(MetricsReader reader, TimeProvider time)
{
    public Sample Take() => new(time.GetUtcNow(), reader.Memory(), reader.MemoryPressure(), reader.OomKillTotal());
}
