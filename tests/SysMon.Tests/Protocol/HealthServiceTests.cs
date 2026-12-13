using SysMon.Metrics;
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
    public void Payload_carries_notes_disk_busy_queue_depth_and_the_idle_flag()
    {
        var sample = SampleBuilder.Make(ioFull: 90.9, busy: new DiskBusy(0.34, 0.34, 0.34, 0.456, 0.456, 0.456));
        var a = HealthAssessor.Assess(sample, Thresholds.Default);
        var report = new HealthReport(a.Status, a.Status, null, a.Reasons, sample, a.Notes, a.IoPsiWithoutDiskActivity);
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.HealthPayload.Write(w, report)));
        var root = d.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(0.3, root.GetProperty("disk_busy_pct").GetDouble());
        Assert.Equal(0.46, root.GetProperty("disk_queue_depth").GetDouble());
        Assert.True(root.GetProperty("io_psi_without_disk_activity").GetBoolean());
        Assert.Contains("no disk congestion", Assert.Single(root.GetProperty("notes").EnumerateArray()).GetString());
    }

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

    [Fact]
    public void Health_payload_reports_the_server_own_memory_or_null()
    {
        var sample = SampleBuilder.Make() with { Server = new ServerMemory(18L << 20, 21L << 20) };
        var report = new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [], sample);
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.HealthPayload.Write(w, report)));
        Assert.Equal(18.0, d.RootElement.GetProperty("server_rss_mib").GetDouble());
        Assert.Equal(21.0, d.RootElement.GetProperty("server_rss_peak_mib").GetDouble());

        using var rig = new TestRig(calmRoot: true);
        using var none = HealthJson(rig);
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("server_rss_mib").ValueKind);
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("server_rss_peak_mib").ValueKind);
    }

    [Fact]
    public void Health_payload_lists_only_visible_disks_in_compact_form()
    {
        using var rig = new TestRig();
        using var d = HealthJson(rig);
        var disks = d.RootElement.GetProperty("disks").EnumerateArray().ToArray();
        Assert.Equal(["/mnt/My Disk", "/srv/b", "/usr/local"], disks.Select(x => x.GetProperty("mount").GetString()));
        var local = disks[2];
        Assert.Equal(25.0, local.GetProperty("avail_pct").GetDouble());
        Assert.Equal(80.0, local.GetProperty("inodes_free_pct").GetDouble());
        Assert.True(local.GetProperty("docker_data").GetBoolean());
        Assert.Equal(["mount", "avail_pct", "avail_mib", "inodes_free_pct", "docker_data"],
            local.EnumerateObject().Select(p => p.Name));
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("psi_io").ValueKind);
    }

    [Fact]
    public void Health_payload_drops_excluded_mounts_and_keeps_them_without_an_exclusion()
    {
        using var rig = new TestRig(exclusion: DiskExclusion.None);
        using var d = HealthJson(rig);
        Assert.Contains("/oem", d.RootElement.GetProperty("disks").EnumerateArray().Select(x => x.GetProperty("mount").GetString()));
    }

    [Fact]
    public void Calm_root_without_mountinfo_has_an_empty_disk_list()
    {
        using var rig = new TestRig(calmRoot: true);
        using var d = HealthJson(rig);
        Assert.Empty(d.RootElement.GetProperty("disks").EnumerateArray());
    }

    [Fact]
    public void Check_reads_fresh_disks_not_the_cache()
    {
        var calls = 0;
        var root = Path.Combine(Fixture.Dir, "root");
        var stats = new Metrics.FakeFsStats(_ =>
        {
            calls++;
            return new SysMon.Metrics.FsStat(4096, 1000, 250, 5000, 4000);
        });
        var time = new ManualTimeProvider(SampleBuilder.T0);
        var sampler = new Sampler(new SysMon.Metrics.MetricsReader(new SysMon.Metrics.ProcFs(root), stats), time);
        var service = new HealthService(sampler, Thresholds.Default, monitor: null);
        service.Check();
        var after = calls;
        service.Check();
        Assert.Equal(after * 2, calls);
    }

    [Fact]
    public void Combine_keeps_cause_specific_advice_in_order_after_the_recovering_line()
    {
        var fresh = HealthAssessor.Assess(
            SampleBuilder.Make(ioFull: 25, disks: [SampleBuilder.Disk("/d", 3)]), Thresholds.Default);
        var reasons = HealthReasons.Combine(HealthStatus.Critical, fresh, HealthStatus.Critical);
        Assert.Equal(
        [
            "IO PSI full avg10=25.0 (> 20)",
            "disk /d available 3.0% (< 5%)",
            HealthAssessor.IoAdvice,
            HealthAssessor.DiskAdvice,
        ], reasons);

        var held = HealthReasons.Combine(HealthStatus.Warn, new Assessment(HealthStatus.Ok, []), HealthStatus.Warn);
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.Advice], held);
    }

    private static Sample IoWarn() => SampleBuilder.Make(ioFull: 25, ioFull60: 30);
    private static Sample DiskWarn() => SampleBuilder.Make(disks: [SampleBuilder.Disk("/d", 8)]);
    private const string HeldWarn = "recovering: status held at warn until 5 calmer samples";

    [Fact]
    public void Held_io_warn_with_calm_fresh_sample_carries_io_advice_only()
    {
        using var rig = new TestRig(calmRoot: true, monitorScript: [IoWarn(), SampleBuilder.Make()], ticks: 2);
        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Warn, report.Status);
        Assert.Equal([HeldWarn, HealthAssessor.IoAdvice], report.Reasons);
    }

    [Fact]
    public void Held_disk_warn_with_calm_fresh_sample_carries_disk_advice_only()
    {
        using var rig = new TestRig(calmRoot: true, monitorScript: [DiskWarn(), SampleBuilder.Make()], ticks: 2);
        Assert.Equal([HeldWarn, HealthAssessor.DiskAdvice], rig.Health.Check().Reasons);
    }

    private static Sample CpuWarn() => SampleBuilder.Make(cpuSome10: 90, cpuSome60: 70);

    [Fact]
    public void Held_cpu_warn_with_calm_fresh_sample_carries_cpu_advice_only()
    {
        using var rig = new TestRig(calmRoot: true, monitorScript: [CpuWarn(), SampleBuilder.Make()], ticks: 2,
            thresholds: SampleBuilder.CpuWarnOn);
        var report = rig.Health.Check();
        Assert.Equal(HealthStatus.Warn, report.Status);
        Assert.Equal([HeldWarn, HealthAssessor.CpuAdvice], report.Reasons);
    }

    [Fact]
    public void Combine_puts_cpu_advice_last_in_canonical_order()
    {
        var fresh = HealthAssessor.Assess(SampleBuilder.Make(cpuSome10: 0, cpuSome60: 60, disks: [SampleBuilder.Disk("/d", 8)]), SampleBuilder.CpuWarnOn);
        var reasons = HealthReasons.Combine(HealthStatus.Critical, fresh, HealthStatus.Critical,
            [HealthAssessor.CpuAdvice, HealthAssessor.Advice]);
        Assert.Equal(
        [
            "disk /d available 8.0% (< 10%)",
            "CPU PSI some avg60=60.0 (>= 50)",
            "recovering: status held at critical until 5 calmer samples",
            HealthAssessor.Advice,
            HealthAssessor.DiskAdvice,
            HealthAssessor.CpuAdvice,
        ], reasons);
    }

    [Fact]
    public void Payload_carries_psi_cpu_and_the_cpu_note()
    {
        var sample = SampleBuilder.Make(cpuSome10: 84, cpuSome60: 20);
        var a = HealthAssessor.Assess(sample, Thresholds.Default);
        var report = new HealthReport(a.Status, a.Status, null, a.Reasons, sample, a.Notes);
        using var d = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.HealthPayload.Write(w, report)));
        var root = d.RootElement;
        Assert.Equal("ok", root.GetProperty("status").GetString());
        Assert.Equal(84.0, root.GetProperty("psi_cpu").GetProperty("some").GetProperty("avg10").GetDouble());
        Assert.Equal("CPU PSI some avg10=84.0 (>= 50): runnable tasks are waiting for CPU",
            Assert.Single(root.GetProperty("notes").EnumerateArray()).GetString());

        var none = SampleBuilder.Make();
        using var d2 = JsonDocument.Parse(JsonOut.Write(w => SysMon.Protocol.Payloads.HealthPayload.Write(w,
            new HealthReport(HealthStatus.Ok, HealthStatus.Ok, null, [], none))));
        Assert.Equal(JsonValueKind.Null, d2.RootElement.GetProperty("psi_cpu").ValueKind);
    }

    [Fact]
    public void Combine_adds_held_advice_to_fresh_advice_in_canonical_order_without_duplicates()
    {
        var fresh = HealthAssessor.Assess(SampleBuilder.Make(ioFull: 25, ioFull60: 30), Thresholds.Default);
        var reasons = HealthReasons.Combine(HealthStatus.Critical, fresh, HealthStatus.Critical,
            [HealthAssessor.IoAdvice, HealthAssessor.Advice]);
        Assert.Equal(
        [
            "IO PSI full avg10=25.0 (> 20)",
            "recovering: status held at critical until 5 calmer samples",
            HealthAssessor.Advice,
            HealthAssessor.IoAdvice,
        ], reasons);
    }

    [Fact]
    public void Combine_without_held_advice_falls_back_to_the_memory_advice()
    {
        var calm = new Assessment(HealthStatus.Ok, []);
        Assert.Equal([HeldWarn, HealthAssessor.Advice], HealthReasons.Combine(HealthStatus.Warn, calm, HealthStatus.Warn));
        Assert.Equal([HeldWarn, HealthAssessor.Advice], HealthReasons.Combine(HealthStatus.Warn, calm, HealthStatus.Warn, []));
    }

    [Fact]
    public void Held_advice_is_ignored_when_the_status_is_not_held()
    {
        var calm = new Assessment(HealthStatus.Ok, []);
        Assert.Empty(HealthReasons.Combine(HealthStatus.Ok, calm, HealthStatus.Ok, [HealthAssessor.IoAdvice]));
    }
}
