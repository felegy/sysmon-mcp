namespace SysMon.Monitor;

public sealed record HealthSnapshot(Sample Sample, Assessment Raw, HealthStatus Effective, DateTimeOffset At)
{
    /// <summary>
    /// The advice lines of the last raw assessment that justified the effective status, so a held status keeps the
    /// advice of the category that raised it. Empty when the effective status is ok or nothing is known.
    /// </summary>
    public IReadOnlyList<string> HeldAdvice { get; init; } = [];

    /// <summary>
    /// An IO warning is in effect: the effective (post-hysteresis) status is warn or worse and the raw assessment that
    /// produced it had an IO reason. During a hysteresis hold after IO calmed down this is false, so it cannot re-arm.
    /// </summary>
    public bool IoWarnActive => Effective >= HealthStatus.Warn && Raw.IoWarning;
}
