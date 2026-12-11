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
    Sample Sample,
    IReadOnlyList<string>? Notes = null,
    bool IoPsiWithoutDiskActivity = false);

/// <summary>Combines a fresh sample with the monitor's state into the payload of the health tool and resource.</summary>
public sealed class HealthService(Sampler sampler, Thresholds thresholds, HealthMonitor? monitor)
{
    /// <summary>
    /// The avg60 IO rule only keeps a warning the monitor already has, so without a monitor (a standalone --check) only
    /// the avg10 rule applies.
    /// </summary>
    public HealthReport Check()
    {
        var sample = sampler.Take(freshDisks: true);
        var fresh = HealthAssessor.Assess(sample, thresholds, monitor?.Current?.IoWarnActive ?? false);
        var held = monitor?.Current?.Effective;
        var status = held is { } h && h > fresh.Status ? h : fresh.Status;

        var reasons = HealthReasons.Combine(status, fresh, held, monitor?.Current?.HeldAdvice);

        return new HealthReport(status, fresh.Status, held, reasons, sample, fresh.Notes, fresh.IoPsiWithoutDiskActivity);
    }

    public void WriteHealth(Utf8JsonWriter w) => HealthPayload.Write(w, Check());
}
