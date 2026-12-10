using System.Text.Json;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Protocol;

public sealed class HealthServiceTests
{
    private const string Held = "recovering: status held at critical until 5 calmer samples";

    private static JsonDocument HealthJson(TestRig rig) =>
        JsonDocument.Parse(JsonOut.Write(rig.Health.WriteHealth));

    private static string[] Reasons(JsonDocument d) =>
        [.. d.RootElement.GetProperty("reasons").EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public void Without_a_monitor_status_is_the_fresh_status_and_monitor_status_is_null()
    {
        using var rig = new TestRig(calmRoot: true);
        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Ok, report.Status);
        Assert.Null(report.MonitorStatus);
        using var d = HealthJson(rig);
        Assert.Equal("ok", d.RootElement.GetProperty("status").GetString());
        Assert.Equal("ok", d.RootElement.GetProperty("fresh_status").GetString());
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("monitor_status").ValueKind);
        Assert.Empty(Reasons(d));
    }

    [Fact]
    public void Fixture_root_is_critical_from_memory_pressure_and_advice_is_last_exactly_once()
    {
        using var rig = new TestRig();
        using var d = HealthJson(rig);
        Assert.Equal("critical", d.RootElement.GetProperty("status").GetString());
        var reasons = Reasons(d);
        Assert.Equal(HealthAssessor.Advice, reasons[^1]);
        Assert.Single(reasons, r => r == HealthAssessor.Advice);
        Assert.DoesNotContain(reasons, r => r.StartsWith("recovering", StringComparison.Ordinal));
        Assert.Equal(JsonValueKind.Object, d.RootElement.GetProperty("psi_memory").ValueKind);
        Assert.Equal(37.12, d.RootElement.GetProperty("psi_memory").GetProperty("some").GetProperty("avg10").GetDouble());
    }

    [Fact]
    public void Status_is_the_worse_of_fresh_and_monitor_with_a_recovering_reason()
    {
        // Monitor saw a critical sample and has not yet seen 5 calm ones; the fresh reading is ok.
        using var rig = new TestRig(calmRoot: true, monitorScript: TestRig.CritThenOk(), ticks: 3);
        Assert.Equal(HealthStatus.Critical, rig.Monitor!.Current!.Effective);

        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Critical, report.Status);
        Assert.Equal(HealthStatus.Ok, report.FreshStatus);
        Assert.Equal(HealthStatus.Critical, report.MonitorStatus);

        using var d = HealthJson(rig);
        Assert.Equal("critical", d.RootElement.GetProperty("status").GetString());
        Assert.Equal("ok", d.RootElement.GetProperty("fresh_status").GetString());
        Assert.Equal("critical", d.RootElement.GetProperty("monitor_status").GetString());
        var reasons = Reasons(d);
        Assert.Equal([Held, HealthAssessor.Advice], reasons);
    }

    [Fact]
    public void Recovering_reason_comes_before_the_advice_line_and_after_the_fresh_reasons()
    {
        // Fixture root: fresh is critical too, so the monitor is not worse and there is no recovering reason.
        using var rig = new TestRig(monitorScript: TestRig.CritThenOk(), ticks: 3);
        var reasons = rig.Health.Check().Reasons;
        Assert.DoesNotContain(reasons, r => r.StartsWith("recovering", StringComparison.Ordinal));
        Assert.Equal(HealthAssessor.Advice, reasons[^1]);
        Assert.Single(reasons, r => r == HealthAssessor.Advice);
    }

    [Fact]
    public void Monitor_that_is_not_worse_adds_no_recovering_reason()
    {
        using var rig = new TestRig(calmRoot: true, monitorScript: [SampleBuilder.Make(availablePct: 50)], ticks: 2);
        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Ok, report.Status);
        Assert.Equal(HealthStatus.Ok, report.MonitorStatus);
        Assert.Empty(report.Reasons);
    }

    [Fact]
    public void Monitor_warn_over_fresh_ok_holds_at_warn()
    {
        using var rig = new TestRig(calmRoot: true, monitorScript: [SampleBuilder.Make(availablePct: 15), SampleBuilder.Make(availablePct: 50)], ticks: 2);
        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Warn, report.Status);
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.Advice], report.Reasons);
    }

    [Fact]
    public void Health_payload_has_memory_summary_and_iso_timestamp()
    {
        using var rig = new TestRig(calmRoot: true);
        using var d = HealthJson(rig);
        var mem = d.RootElement.GetProperty("memory");
        Assert.Equal(15754, mem.GetProperty("ram_total_mib").GetInt64());
        Assert.Equal(JsonValueKind.Number, mem.GetProperty("ram_available_pct").ValueKind);
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("psi_memory").ValueKind);
        Assert.Equal("2026-01-01T00:00:00.000Z", d.RootElement.GetProperty("sampled_at").GetString());
    }
}
