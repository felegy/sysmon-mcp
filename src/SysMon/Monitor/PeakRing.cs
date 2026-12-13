namespace SysMon.Monitor;

/// <summary>Compact per-sample record kept in the ring.</summary>
public readonly record struct PeakSample(
    DateTimeOffset At,
    double? AvailablePct,
    long? AvailableBytes,
    double? SwapFreePct,
    double? PsiSomeAvg10,
    double? PsiFullAvg10,
    HealthStatus Status,
    long? OomKillTotal,
    double? IoFullAvg10 = null,
    double? DiskMinAvailPct = null,
    string? DiskMinMount = null,
    double? DockerDataMinAvailPct = null,
    double? CpuSomeAvg10 = null,
    double? RamDropPp = null,
    long? ServerRssBytes = null);

/// <summary>Fixed-size circular buffers of samples and transitions. Thread-safe (one writer, many readers).</summary>
public sealed class PeakRing
{
    public static readonly TimeSpan MaxWindow = TimeSpan.FromHours(1);
    private static readonly TimeSpan MinWindow = TimeSpan.FromSeconds(1);

    /// <summary>Per-container maxima; filled by the <see cref="ContainerWatcher"/>, summarised with the same window.</summary>
    public ContainerPeaks Containers { get; } = new();

    /// <summary>Per watched-cgroup maxima; filled by <see cref="Add"/>, summarised with the same window.</summary>
    public WatchedPeaks Watched { get; } = new();

    private readonly Lock _lock = new();
    private readonly PeakSample[] _samples;
    private readonly Transition?[] _transitions;
    private int _sampleNext, _sampleCount, _transNext, _transCount;

    public PeakRing(int sampleCapacity, int transitionCapacity = 256)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sampleCapacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(transitionCapacity, 1);
        _samples = new PeakSample[sampleCapacity];
        _transitions = new Transition?[transitionCapacity];
    }

    public static int CapacityFor(TimeSpan interval, TimeSpan maxWindow)
    {
        if (interval <= TimeSpan.Zero) return 20000;
        var n = Math.Ceiling(maxWindow / interval) + 1;
        return (int)Math.Clamp(n, 60, 20000);
    }

    /// <param name="ramDropPp">The fall in RAM available over the drop window at this sample; null if there is too little history.</param>
    public void Add(Sample sample, HealthStatus raw, double? ramDropPp = null)
    {
        var mem = sample.Memory;
        double? diskMin = null;
        string? diskMount = null;
        double? dockerMin = null;
        foreach (var d in sample.Disks)
        {
            if (d.Visible && d.Error is null && d.AvailPct is { } p && (diskMin is null || p < diskMin))
            {
                diskMin = p;
                diskMount = d.MountPoint;
            }
            if (d.DockerData && d.Visible && d.Error is null && d.AvailPct is { } dp && (dockerMin is null || dp < dockerMin))
                dockerMin = dp;
        }

        var entry = new PeakSample(
            sample.At,
            mem?.AvailablePct,
            mem?.AvailableBytes,
            mem?.SwapFreePct,
            sample.MemoryPressure?.Some?.Avg10,
            sample.MemoryPressure?.Full?.Avg10,
            raw,
            sample.OomKillTotal,
            sample.IoPressure?.Full?.Avg10,
            diskMin,
            diskMount,
            dockerMin,
            sample.CpuPressure?.Some?.Avg10,
            ramDropPp,
            sample.Server?.RssBytes);
        Watched.Record(sample.At, sample.Watched);
        lock (_lock)
        {
            _samples[_sampleNext] = entry;
            _sampleNext = (_sampleNext + 1) % _samples.Length;
            if (_sampleCount < _samples.Length) _sampleCount++;
        }
    }

    public void AddTransition(Transition transition)
    {
        lock (_lock)
        {
            _transitions[_transNext] = transition;
            _transNext = (_transNext + 1) % _transitions.Length;
            if (_transCount < _transitions.Length) _transCount++;
        }
    }

    public PeakSummary Summarize(TimeSpan window, DateTimeOffset now)
    {
        window = window < MinWindow ? MinWindow : window > MaxWindow ? MaxWindow : window;
        var from = now - window;

        int count = 0;
        double? minPct = null, minBytes = null, minSwap = null, maxSome = null, maxFull = null, maxIo = null, minDisk = null, minDocker = null, maxCpu = null, maxDrop = null;
        long? maxServerRss = null;
        string? minDiskMount = null;
        var worst = HealthStatus.Ok;
        long? firstOom = null, lastOom = null;
        int oomValues = 0;
        var transitions = new List<Transition>();

        lock (_lock)
        {
            var start = (_sampleNext - _sampleCount + _samples.Length) % _samples.Length;
            for (var i = 0; i < _sampleCount; i++)
            {
                var s = _samples[(start + i) % _samples.Length];
                if (s.At < from) continue;
                count++;
                if (s.AvailablePct is { } p && (minPct is null || p < minPct)) minPct = p;
                if (s.AvailableBytes is { } b && (minBytes is null || b < minBytes)) minBytes = b;
                if (s.SwapFreePct is { } sw && (minSwap is null || sw < minSwap)) minSwap = sw;
                if (s.PsiSomeAvg10 is { } so && (maxSome is null || so > maxSome)) maxSome = so;
                if (s.PsiFullAvg10 is { } f && (maxFull is null || f > maxFull)) maxFull = f;
                if (s.IoFullAvg10 is { } io && (maxIo is null || io > maxIo)) maxIo = io;
                if (s.CpuSomeAvg10 is { } cp && (maxCpu is null || cp > maxCpu)) maxCpu = cp;
                if (s.RamDropPp is { } rd && (maxDrop is null || rd > maxDrop)) maxDrop = rd;
                if (s.ServerRssBytes is { } sr && (maxServerRss is null || sr > maxServerRss)) maxServerRss = sr;
                if (s.DiskMinAvailPct is { } dk && (minDisk is null || dk < minDisk))
                {
                    minDisk = dk;
                    minDiskMount = s.DiskMinMount;
                }
                if (s.DockerDataMinAvailPct is { } dd && (minDocker is null || dd < minDocker)) minDocker = dd;
                if (s.Status > worst) worst = s.Status;
                if (s.OomKillTotal is { } o)
                {
                    firstOom ??= o;
                    lastOom = o;
                    oomValues++;
                }
            }

            var tStart = (_transNext - _transCount + _transitions.Length) % _transitions.Length;
            for (var i = 0; i < _transCount; i++)
            {
                var t = _transitions[(tStart + i) % _transitions.Length]!;
                if (t.At >= from) transitions.Add(t);
            }
        }

        return new PeakSummary(
            window.TotalSeconds,
            count,
            minPct,
            minBytes / (1024.0 * 1024.0),
            minSwap,
            maxSome,
            maxFull,
            worst,
            oomValues >= 2 ? lastOom - firstOom : null,
            transitions,
            maxIo,
            minDisk,
            minDiskMount,
            Containers.Summarize(window, now, 10),
            minDocker,
            maxCpu,
            maxDrop,
            maxServerRss / (1024.0 * 1024.0),
            Watched.Summarize(window, now));
    }
}
