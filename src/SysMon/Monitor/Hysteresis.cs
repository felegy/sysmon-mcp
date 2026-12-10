namespace SysMon.Monitor;

/// <summary>
/// Escalates immediately, de-escalates only after N consecutive calmer samples, and then only to the worst level seen
/// in that calm run. Not thread-safe: driven by the single tick thread.
/// </summary>
public sealed class Hysteresis
{
    private readonly int _calmRequired;
    private int _calm;
    private HealthStatus _worstInRun;

    public Hysteresis(int calmSamplesRequired = 5)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(calmSamplesRequired, 1);
        _calmRequired = calmSamplesRequired;
    }

    public HealthStatus Current { get; private set; } = HealthStatus.Ok;

    /// <returns>true if <see cref="Current"/> changed.</returns>
    public bool Step(HealthStatus raw)
    {
        if (raw > Current)
        {
            Current = raw;
            _calm = 0;
            return true;
        }

        if (raw == Current)
        {
            _calm = 0;
            return false;
        }

        if (_calm == 0 || raw > _worstInRun) _worstInRun = raw;
        _calm++;
        if (_calm < _calmRequired) return false;

        Current = _worstInRun;
        _calm = 0;
        return true;
    }
}
