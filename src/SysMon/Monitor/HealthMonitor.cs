using SysMon.Metrics;

namespace SysMon.Monitor;

/// <summary>
/// Samples, assesses, applies hysteresis, records peaks and raises <see cref="Changed"/> on effective status changes.
/// <see cref="Tick"/> must be driven by a single thread (<see cref="RunAsync"/> or the caller).
/// </summary>
public sealed class HealthMonitor(
    Func<Sample> sample,
    Thresholds thresholds,
    PeakRing peaks,
    TimeProvider time,
    int calmSamplesRequired = 5,
    Action<Exception>? onError = null,
    ContainerWatcher? containers = null,
    KillIdentifier? killIdentifier = null)
{
    private readonly Hysteresis _hysteresis = new(calmSamplesRequired);
    private volatile HealthSnapshot? _current;
    private IReadOnlyList<string> _heldAdvice = [];
    private readonly RamTrend _ramTrend = new(TimeSpan.FromSeconds(thresholds.RamDropWindowS));

    /// <summary>The recent RAM history behind the fast-drop rule; the health tool reads it for its fresh sample.</summary>
    public RamTrend RamTrend => _ramTrend;

    private readonly PsiTrend _psiTrend = new(TimeSpan.FromSeconds(thresholds.PsiFastWindowS));

    /// <summary>The recent memory PSI totals behind the short-window stall rate; the health tool reads it for its fresh sample.</summary>
    public PsiTrend PsiTrend => _psiTrend;

    /// <summary>Latest published snapshot; null before the first successful tick.</summary>
    public HealthSnapshot? Current => _current;

    public PeakRing Peaks => peaks;

    /// <summary>Feeds container rates and peaks on each tick; null if container data is not collected.</summary>
    public ContainerWatcher? Containers => containers;

    /// <summary>
    /// Raised synchronously on the tick thread, once per effective status change. Handlers must not block (the push
    /// hub enqueues to bounded queues). <see cref="Current"/> is already the new snapshot. A throwing handler is reported to onError and does not affect the others.
    /// </summary>
    public event Action<HealthChange>? Changed;

    /// <summary>Raised once, on the first successful tick, before <see cref="Changed"/> for that tick (same rules as <see cref="Changed"/>).</summary>
    public event Action<HealthSnapshot>? FirstSnapshot;

    private bool _first = true;

    /// <summary>One sampling step. Never throws: any failure goes to onError and leaves the state unchanged.</summary>
    public void Tick()
    {
        try
        {
            var s = sample();
            var now = time.GetUtcNow();
            RamFall? span = null;
            if (s.Memory is { } mem)
            {
                span = _ramTrend.Span(now, mem.AvailablePct);
                _ramTrend.Add(now, mem.AvailablePct);
            }
            var rates = _psiTrend.Rates(now, s.MemoryPressure);
            _psiTrend.Add(now, s.MemoryPressure);
            var cur = _current;
            var raw = HealthAssessor.Assess(s, thresholds, cur?.IoWarnActive ?? false,
                cur?.RamActive ?? HealthStatus.Ok, cur?.SwapWarnActive ?? false, span, rates, cur?.SliceActive ?? HealthStatus.Ok);
            peaks.Add(s, raw.Status, span?.DropPp);
            containers?.Observe(s.At);

            var before = _hysteresis.Current;
            var changed = _hysteresis.Step(raw.Held);
            var effective = _hysteresis.Current;
            if (effective == HealthStatus.Ok) _heldAdvice = [];
            else if (raw.Status != HealthStatus.Ok && raw.Status >= effective)
                _heldAdvice = raw.Reasons.Where(HealthAssessor.IsAdvice).ToList();
            var snapshot = new HealthSnapshot(s, raw, effective, now) { HeldAdvice = _heldAdvice };

            // Published before the events: a client that reads the health right after a push must see the new status, since
            // no second push would correct a stale answer.
            _current = snapshot;

            if (_first)
            {
                _first = false;
                Raise(FirstSnapshot, snapshot);
            }

            if (changed)
            {
                peaks.AddTransition(new Transition(snapshot.At, before, snapshot.Effective, raw.Reasons));
                Raise(Changed, new HealthChange(before, snapshot.Effective, snapshot));
            }

            // Kills only happen under pressure: keep the top-process snapshot only while not ok, so an idle host does not
            // scan /proc every tick.
            if (effective != HealthStatus.Ok) TakeProcessSnapshot(snapshot.At);
        }
        catch (Exception ex)
        {
            ReportError(ex);
        }
    }

    /// <summary>
    /// One Tick immediately, then one per <paramref name="interval"/> until cancellation; returns normally when
    /// cancelled. The loop runs on its own dedicated (LongRunning) thread and waits synchronously: the sampler does
    /// blocking file I/O and may stall, which must never occupy or starve a thread-pool thread.
    /// </summary>
    public Task RunAsync(TimeSpan interval, CancellationToken ct) =>
        Task.Factory.StartNew(() => Loop(interval, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Loop(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(interval, time);
            while (!ct.IsCancellationRequested)
            {
                Tick();
                if (!timer.WaitForNextTickAsync(ct).AsTask().GetAwaiter().GetResult()) break;
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void TakeProcessSnapshot(DateTimeOffset at) => killIdentifier?.Snapshot(at);

    private void Raise<T>(Action<T>? handlers, T arg)
    {
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList())
        {
            try
            {
                ((Action<T>)handler)(arg);
            }
            catch (Exception ex)
            {
                ReportError(ex);
            }
        }
    }

    private void ReportError(Exception ex)
    {
        try
        {
            onError?.Invoke(ex);
        }
        catch
        {
            // The error sink itself failed; nothing left to do and the loop must survive.
        }
    }
}
