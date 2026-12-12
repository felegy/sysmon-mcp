using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Keeps the previous raw counters of up to <see cref="MaxTracked"/> containers (the ones with the most memory) and the
/// rates between the last two observations. Ids that vanish are dropped on the next observation. Thread-safe: the
/// monitor thread observes, tool calls read.
/// </summary>
public sealed class ContainerRateTracker
{
    public const int MaxTracked = 64;

    private readonly Lock _lock = new();
    private Dictionary<string, ContainerUsage> _previous = [];
    private DateTimeOffset? _previousAt;
    private ContainerRates _latest = ContainerRates.None;
    private DateTimeOffset? _latestAt;

    public int TrackedCount
    {
        get { lock (_lock) return _previous.Count; }
    }

    /// <summary>Rates between the last two observations of each id, now available as <see cref="Latest"/>.</summary>
    public IReadOnlyDictionary<string, ContainerRate> Observe(DateTimeOffset at, IEnumerable<ContainerUsage> rows)
    {
        var current = new Dictionary<string, ContainerUsage>();
        foreach (var row in rows.OrderByDescending(r => r.MemoryCurrentBytes ?? -1).ThenBy(r => r.Id, StringComparer.Ordinal))
        {
            if (current.Count >= MaxTracked) break;
            current.TryAdd(row.Id, row);
        }

        var rates = new Dictionary<string, ContainerRate>();
        lock (_lock)
        {
            var window = _previousAt is { } p ? at - p : TimeSpan.Zero;
            if (window > TimeSpan.Zero)
            {
                foreach (var (id, row) in current)
                    if (_previous.TryGetValue(id, out var before) && ContainerRate.Between(before, row, window) is { } rate)
                        rates[id] = rate;
            }
            _latest = new ContainerRates("monitor", window.TotalMilliseconds, rates);
            _latestAt = at;
            _previous = current;
            _previousAt = at;
        }
        return rates;
    }

    /// <summary>The newest rates, or null if nothing was observed within <paramref name="maxAge"/> of <paramref name="now"/>.</summary>
    public ContainerRates? Latest(DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_lock)
        {
            if (_latestAt is not { } at || now < at || now - at > maxAge || _latest.ById.Count == 0) return null;
            return _latest;
        }
    }

    /// <summary>
    /// The <paramref name="n"/> tracked containers with the most memory from the last observation, each with its rate
    /// (null without a window); empty if nothing was observed within <paramref name="maxAge"/> of <paramref name="now"/>.
    /// </summary>
    public IReadOnlyList<(ContainerUsage Row, ContainerRate? Rate)> Top(int n, DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_lock)
        {
            if (_latestAt is not { } at || now < at || now - at > maxAge) return [];
            return [.. _previous.Values
                .OrderByDescending(r => r.MemoryCurrentBytes ?? -1).ThenBy(r => r.Id, StringComparer.Ordinal)
                .Take(n)
                .Select(r => (r, _latest.ById.GetValueOrDefault(r.Id)))];
        }
    }
}
