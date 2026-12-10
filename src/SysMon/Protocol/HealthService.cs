using System.Text.Json;
using SysMon.Monitor;
using SysMon.Protocol.Payloads;

namespace SysMon.Protocol;

/// <summary>
/// The result of one health check. <see cref="Status"/> is the worse of the fresh measurement and the monitor's
/// effective (hysteresis-held) status.
/// </summary>
public sealed record HealthReport(
    HealthStatus Status,
    HealthStatus FreshStatus,
    HealthStatus? MonitorStatus,
    IReadOnlyList<string> Reasons,
    Sample Sample);

/// <summary>Combines a fresh sample with the monitor's state into the payload of the health tool and resource.</summary>
public sealed class HealthService(Sampler sampler, Thresholds thresholds, HealthMonitor? monitor)
{
    /// <summary>Matches the monitor's default hysteresis (5 consecutive calmer samples).</summary>
    private const int CalmSamples = 5;

    public HealthReport Check()
    {
        var sample = sampler.Take();
        var fresh = HealthAssessor.Assess(sample, thresholds);
        var held = monitor?.Current?.Effective;
        var status = held is { } h && h > fresh.Status ? h : fresh.Status;

        // The advice line is last and appears exactly once whenever the final status is not ok.
        var reasons = fresh.Reasons.Where(r => r != HealthAssessor.Advice).ToList();
        if (held is { } worse && worse > fresh.Status)
            reasons.Add($"recovering: status held at {worse.ToWire()} until {CalmSamples} calmer samples");
        if (status != HealthStatus.Ok) reasons.Add(HealthAssessor.Advice);

        return new HealthReport(status, fresh.Status, held, reasons, sample);
    }

    public void WriteHealth(Utf8JsonWriter w) => HealthPayload.Write(w, Check());
}
