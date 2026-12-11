namespace SysMon.Monitor;

public sealed record HealthSnapshot(Sample Sample, Assessment Raw, HealthStatus Effective, DateTimeOffset At)
{
    /// <summary>
    /// An IO warning is in effect: the effective (post-hysteresis) status is warn or worse and the raw assessment that
    /// produced it had an IO reason. During a hysteresis hold after IO calmed down this is false, so it cannot re-arm.
    /// </summary>
    public bool IoWarnActive => Effective >= HealthStatus.Warn && Raw.IoWarning;
}
