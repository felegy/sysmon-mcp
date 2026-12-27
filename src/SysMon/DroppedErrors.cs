namespace SysMon;

/// <summary>
/// Reports failures that must not stop the service and would otherwise leave no trace: per place the first one, then at
/// most one per <see cref="Every"/>, so a step that fails on every tick cannot fill the log. Only the type of the
/// exception is passed on, because a message may hold a path or data. Thread-safe; never throws.
/// </summary>
public sealed class DroppedErrors(TimeProvider time, Action<string, string> warn)
{
    public static readonly TimeSpan Every = TimeSpan.FromHours(1);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _last = [];

    /// <param name="place">A fixed name of the step that failed; see docs/configuration.md.</param>
    public void Report(string place, Exception error)
    {
        try
        {
            var now = time.GetUtcNow();
            lock (_gate)
            {
                // A clock that was set back must not silence a place until it has caught up.
                if (_last.TryGetValue(place, out var last) && now >= last && now - last < Every) return;
                _last[place] = now;
            }

            warn(place, error.GetType().Name);
        }
        catch (Exception)
        {
            // The log sink itself failed; the caller goes on as if nothing had happened.
        }
    }
}
