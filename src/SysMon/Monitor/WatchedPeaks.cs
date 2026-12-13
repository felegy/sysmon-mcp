using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>Maxima of one watched cgroup over the peaks window; the nulls mean "never known" (no limit, no PSI file).</summary>
public sealed record WatchedPeak(
    string Path, string Name, double MaxWorkingSetMib, double? MaxPctOfLimit, double? MaxPsiSomeAvg10, long OomKills);

/// <summary>
/// Per watched cgroup maxima over the peaks window, in 10 s time buckets like <see cref="ContainerPeaks"/> (so memory is
/// bounded by the number of configured cgroups). A query includes every bucket that overlaps the window. Thread-safe.
/// </summary>
public sealed class WatchedPeaks
{
    private static readonly TimeSpan Span = TimeSpan.FromSeconds(10);

    private sealed class Entry(string path, string name)
    {
        public string Path { get; } = path;
        public string Name { get; set; } = name;
        public long WorkingSet;
        public double? Pct;
        public double? Psi;
        public long OomKills;
    }

    private sealed class Bucket
    {
        public long Stamp = long.MinValue;
        public readonly Dictionary<string, Entry> Entries = [];
    }

    private readonly Lock _lock = new();
    private readonly long _spanMs = (long)Span.TotalMilliseconds;
    private readonly Bucket?[] _buckets = new Bucket?[(int)Math.Ceiling(PeakRing.MaxWindow / Span) + 2];

    public void Record(DateTimeOffset at, IReadOnlyList<WatchedUsage> watched)
    {
        if (watched.Count == 0) return;
        var stamp = Math.DivRem(at.ToUnixTimeMilliseconds(), _spanMs, out _);
        lock (_lock)
        {
            var slot = (int)(((stamp % _buckets.Length) + _buckets.Length) % _buckets.Length);
            var b = _buckets[slot] ??= new Bucket();
            if (b.Stamp != stamp)
            {
                b.Entries.Clear();
                b.Stamp = stamp;
            }

            foreach (var w in watched)
            {
                if (!w.Present) continue;
                if (!b.Entries.TryGetValue(w.Path, out var e)) b.Entries[w.Path] = e = new Entry(w.Path, w.Name);
                if (w.WorkingSetBytes is { } ws && ws > e.WorkingSet) e.WorkingSet = ws;
                if (w.PctOfLimit is { } p && (e.Pct is null || p > e.Pct)) e.Pct = p;
                if (w.Psi?.Some is { } some && (e.Psi is null || some.Avg10 > e.Psi)) e.Psi = some.Avg10;
                e.OomKills += w.OomKillIncrease;
            }
        }
    }

    /// <summary>One row per cgroup seen present in the window, in path order.</summary>
    public IReadOnlyList<WatchedPeak> Summarize(TimeSpan window, DateTimeOffset now)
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
                    if (!merged.TryGetValue(e.Path, out var m)) merged[e.Path] = m = new Entry(e.Path, e.Name);
                    if (e.WorkingSet > m.WorkingSet) m.WorkingSet = e.WorkingSet;
                    if (e.Pct is { } p && (m.Pct is null || p > m.Pct)) m.Pct = p;
                    if (e.Psi is { } s && (m.Psi is null || s > m.Psi)) m.Psi = s;
                    m.OomKills += e.OomKills;
                }
            }
        }

        return merged.Values.OrderBy(e => e.Path, StringComparer.Ordinal)
            .Select(e => new WatchedPeak(e.Path, e.Name, e.WorkingSet / (1024.0 * 1024), e.Pct, e.Psi, e.OomKills)).ToList();
    }
}
