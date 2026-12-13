namespace SysMon.Monitor;

/// <param name="IoMibPerSecMax">The largest read+write MiB/s the monitor observed; null if no rate was ever known.</param>
/// <param name="MemoryPeakBytes">
/// The largest memory: the larger of the sampled memory.current and the cgroup's own memory.peak where that is new
/// information (see <see cref="ContainerWatcher"/>), so a short allocation between two samples still shows.
/// </param>
/// <param name="OomKills">Kernel OOM kills of a process of this container in the window (from the kernel journal).</param>
public sealed record ContainerPeak(
    string Id, string Kind, string Runtime, double? CpuPctMax, long MemoryPeakBytes, DateTimeOffset LastSeen, double? IoMibPerSecMax = null,
    int OomKills = 0);

/// <summary>
/// Per-container maxima over the peaks window, kept in time buckets (10 s each, one hour) instead of per-sample lists,
/// so memory is bounded: at most <see cref="PerBucket"/> containers per bucket. When a bucket is full, a new id replaces
/// the one with the smallest memory peak only if its own memory is larger, otherwise it is not recorded in that bucket.
/// A query includes every bucket that overlaps the window, so it can reach up to one bucket (10 s) further back.
/// Thread-safe.
/// </summary>
public sealed class ContainerPeaks
{
    public const int PerBucket = 32;
    public static readonly TimeSpan DefaultBucket = TimeSpan.FromSeconds(10);

    private sealed class Entry(string id, string kind, string runtime)
    {
        public string Id { get; } = id;
        public string Kind { get; } = kind;
        public string Runtime { get; } = runtime;
        public long Memory;
        public double? Cpu;
        public double? Io;
        public int OomKills;
        public DateTimeOffset LastSeen;
    }

    private sealed class Bucket
    {
        public long Stamp = long.MinValue;
        public readonly Dictionary<string, Entry> Entries = [];
    }

    private readonly Lock _lock = new();
    private readonly long _spanMs;
    private readonly Bucket[] _buckets;

    public ContainerPeaks(TimeSpan? bucket = null, TimeSpan? maxWindow = null)
    {
        _spanMs = (long)(bucket ?? DefaultBucket).TotalMilliseconds;
        ArgumentOutOfRangeException.ThrowIfLessThan(_spanMs, 1L);
        var count = (int)Math.Ceiling((maxWindow ?? PeakRing.MaxWindow).TotalMilliseconds / _spanMs) + 2;
        _buckets = new Bucket[count];
    }

    /// <summary>Counts one kernel OOM kill in a container (it may already be gone); <paramref name="memoryBytes"/> is its last known peak.</summary>
    public void RecordOomKill(DateTimeOffset at, string id, string kind, string runtime, long? memoryBytes) =>
        Record(at, id, kind, runtime, memoryBytes, null, null, oomKills: 1);

    public void Record(DateTimeOffset at, string id, string kind, string runtime, long? memoryBytes, double? cpuPct, double? ioMibPerSec = null, int oomKills = 0)
    {
        var stamp = Math.DivRem(at.ToUnixTimeMilliseconds(), _spanMs, out _);
        var mem = memoryBytes ?? 0;
        lock (_lock)
        {
            var slot = (int)(((stamp % _buckets.Length) + _buckets.Length) % _buckets.Length);
            var b = _buckets[slot] ??= new Bucket();
            if (b.Stamp != stamp)
            {
                b.Entries.Clear();
                b.Stamp = stamp;
            }

            if (!b.Entries.TryGetValue(id, out var e))
            {
                if (b.Entries.Count >= PerBucket)
                {
                    Entry? smallest = null;
                    foreach (var other in b.Entries.Values)
                        if (smallest is null || other.Memory < smallest.Memory) smallest = other;
                    if (smallest is null || mem <= smallest.Memory) return;
                    b.Entries.Remove(smallest.Id);
                }
                e = new Entry(id, kind, runtime);
                b.Entries[id] = e;
            }

            if (mem > e.Memory) e.Memory = mem;
            if (cpuPct is { } c && (e.Cpu is null || c > e.Cpu)) e.Cpu = c;
            if (ioMibPerSec is { } io && double.IsFinite(io) && (e.Io is null || io > e.Io)) e.Io = io;
            e.OomKills += oomKills;
            if (at > e.LastSeen) e.LastSeen = at;
        }
    }

    /// <summary>
    /// Maxima per id over the window: the <paramref name="top"/> largest memory peaks, plus every container with
    /// <c>OomKills &gt; 0</c> that is not among them (a small container killed at its own limit is never the biggest, but
    /// is exactly the one that matters). Those extras are capped at <paramref name="top"/> rows, the ones with the most
    /// kills first, then the most recently seen. The result is sorted by memory peak, largest first (ties by id), so it
    /// has at most 2 * <paramref name="top"/> rows.
    /// </summary>
    public IReadOnlyList<ContainerPeak> Summarize(TimeSpan window, DateTimeOffset now, int top)
    {
        var from = Math.DivRem((now - window).ToUnixTimeMilliseconds(), _spanMs, out _);
        var to = Math.DivRem(now.ToUnixTimeMilliseconds(), _spanMs, out _);
        var merged = new Dictionary<string, Entry>();
        lock (_lock)
        {
            foreach (var b in _buckets)
            {
                if (b is null || b.Stamp < from || b.Stamp > to) continue;
                foreach (var e in b.Entries.Values)
                {
                    if (!merged.TryGetValue(e.Id, out var m))
                    {
                        merged[e.Id] = new Entry(e.Id, e.Kind, e.Runtime) { Memory = e.Memory, Cpu = e.Cpu, Io = e.Io, OomKills = e.OomKills, LastSeen = e.LastSeen };
                        continue;
                    }
                    if (e.Memory > m.Memory) m.Memory = e.Memory;
                    if (e.Cpu is { } c && (m.Cpu is null || c > m.Cpu)) m.Cpu = c;
                    if (e.Io is { } io && (m.Io is null || io > m.Io)) m.Io = io;
                    m.OomKills += e.OomKills;
                    if (e.LastSeen > m.LastSeen) m.LastSeen = e.LastSeen;
                }
            }
        }

        var byMemory = merged.Values.OrderByDescending(e => e.Memory).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        var rows = byMemory.Take(top).ToList();
        rows.AddRange(byMemory.Skip(top).Where(e => e.OomKills > 0)
            .OrderByDescending(e => e.OomKills).ThenByDescending(e => e.LastSeen).ThenBy(e => e.Id, StringComparer.Ordinal)
            .Take(top));

        return rows
            .OrderByDescending(e => e.Memory).ThenBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => new ContainerPeak(e.Id, e.Kind, e.Runtime, e.Cpu, e.Memory, e.LastSeen, e.Io, e.OomKills))
            .ToList();
    }
}
