using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol.Payloads;
using SysMon.Protocol;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

public sealed class KillIdentityTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 15, 10, TimeSpan.Zero);
    private const string At = "2026-12-10T12:15:06+0000";
    private const string DockerScope = "/system.slice/docker-eff86e7b774b0123456789abcdef0123456789abcdef0123456789abcdef0123.scope";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-kill-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);
    private readonly MetricsReader _reader;
    private readonly KillIdentifier _id;

    public KillIdentityTests()
    {
        Directory.CreateDirectory(_root);
        _reader = new MetricsReader(new ProcFs(_root));
        _id = new KillIdentifier(_reader, _time);
        Directory.CreateDirectory(Path.Combine(_root, "etc"));
        File.WriteAllText(Path.Combine(_root, "etc", "passwd"), "root:x:0:0:root:/root:/bin/bash\nalice:x:1000:1000::/home/alice:/bin/sh\n");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Proc(int pid, string name, int uid, int ppid, string? cgroup, long rssKb = 1024, string? comm = null)
    {
        var dir = Path.Combine(_root, "proc", pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "status"),
            $"Name:\t{name}\nPPid:\t{ppid}\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\nVmRSS:\t{rssKb} kB\n");
        File.WriteAllText(Path.Combine(dir, "comm"), (comm ?? name) + "\n");
        if (cgroup is not null) File.WriteAllText(Path.Combine(dir, "cgroup"), "0::" + cgroup + "\n");
    }

    private void Remove(int pid) => Directory.Delete(Path.Combine(_root, "proc", pid.ToString(System.Globalization.CultureInfo.InvariantCulture)), recursive: true);

    private static EarlyOomKill Kill(int pid = 4978, string name = "bash", int? uid = 0, string at = At) =>
        new(at, "SIGTERM", pid, name, 1661, uid);

    [Fact]
    public void Live_hit_reads_status_cgroup_and_parent()
    {
        Proc(900, "containerd-shim", 0, 1, "/system.slice/containerd.service");
        Proc(4978, "bash", 0, 900, DockerScope);
        _id.Record(Kill());

        var i = _id.Resolve(Kill());
        Assert.Equal("live", i.IdentifiedBy);
        Assert.Equal(0, i.Uid);
        Assert.Equal("root", i.User);
        Assert.Equal(900, i.Ppid);
        Assert.Equal("containerd-shim", i.Parent);
        Assert.Equal(DockerScope, i.Cgroup);
        Assert.Equal(DockerScope[("/system.slice/".Length)..], i.Unit);
        Assert.Equal("eff86e7b774b", i.ContainerId);
    }

    [Fact]
    public void A_reused_pid_with_another_uid_is_skipped()
    {
        Proc(4978, "bash", 1000, 1, "/user.slice/user-1000.slice/session-3.scope");
        _id.Record(Kill(uid: 0));

        var i = _id.Resolve(Kill(uid: 0));
        Assert.Null(i.IdentifiedBy);
        Assert.Null(i.Ppid);
        Assert.Null(i.Cgroup);
        Assert.Equal(0, i.Uid);
        Assert.Equal("root", i.User);
    }

    [Fact]
    public void Without_a_uid_in_the_log_a_different_name_means_the_pid_was_reused()
    {
        Proc(4978, "sleep", 1000, 1, "/system.slice/x.service");
        _id.Record(Kill(uid: null));
        Assert.Null(_id.Resolve(Kill(uid: null)).IdentifiedBy);

        Proc(5000, "bash", 1000, 1, "/system.slice/x.service");
        _id.Record(Kill(pid: 5000, uid: null));
        var i = _id.Resolve(Kill(pid: 5000, uid: null));
        Assert.Equal("live", i.IdentifiedBy);
        Assert.Equal(1000, i.Uid);
        Assert.Equal("alice", i.User);
    }

    [Fact]
    public void A_gone_process_falls_back_to_the_snapshot()
    {
        Proc(900, "containerd-shim", 0, 1, "/system.slice/containerd.service");
        Proc(4978, "bash", 0, 900, DockerScope);
        _id.Snapshot(T0);
        Remove(4978);
        _id.Record(Kill());

        var i = _id.Resolve(Kill());
        Assert.Equal("snapshot", i.IdentifiedBy);
        Assert.Equal("containerd-shim", i.Parent);
        Assert.Equal("eff86e7b774b", i.ContainerId);
        Assert.Equal("root", i.User);
    }

    [Fact]
    public void The_snapshot_must_match_name_and_uid_and_not_be_too_old()
    {
        Proc(4978, "bash", 0, 1, DockerScope);
        _id.Snapshot(T0);
        Remove(4978);

        _id.Record(Kill(name: "other", uid: null));
        Assert.Null(_id.Resolve(Kill(name: "other", uid: null)).IdentifiedBy);

        _id.Record(Kill(uid: 1000, at: "2026-12-10T12:15:07+0000"));
        Assert.Null(_id.Resolve(Kill(uid: 1000, at: "2026-12-10T12:15:07+0000")).IdentifiedBy);

        _time.Advance(KillIdentifier.SnapshotMaxAge + TimeSpan.FromSeconds(1));
        _id.Record(Kill(at: "2026-12-10T12:15:08+0000"));
        Assert.Null(_id.Resolve(Kill(at: "2026-12-10T12:15:08+0000")).IdentifiedBy);
    }

    [Fact]
    public void Nothing_found_gives_null_identified_by_and_uid_user_from_the_log_only()
    {
        _id.Record(Kill(uid: 1000));
        var i = _id.Resolve(Kill(uid: 1000));
        Assert.Null(i.IdentifiedBy);
        Assert.Equal(1000, i.Uid);
        Assert.Equal("alice", i.User);
        Assert.Null(i.Parent);
        Assert.Null(i.Unit);
    }

    [Fact]
    public void An_unrecorded_kill_resolves_from_the_log_and_a_kill_without_a_time_is_not_recorded()
    {
        Assert.Equal(0, _id.Count);
        _id.Record(Kill(at: null!));
        Assert.Equal(0, _id.Count);
        Assert.Equal("root", _id.Resolve(Kill()).User);
        Assert.Equal(KillIdentity.Unknown, _id.Resolve(Kill(uid: null)));
    }

    [Fact]
    public void The_map_keeps_the_last_100_kills()
    {
        for (var i = 0; i < KillIdentifier.Capacity + 20; i++) _id.Record(Kill(pid: 10_000 + i, at: $"2026-12-10T12:{i / 60:00}:{i % 60:00}+0000"));
        Assert.Equal(KillIdentifier.Capacity, _id.Count);
    }

    [Fact]
    public void The_snapshot_keeps_the_20_largest_processes()
    {
        for (var i = 1; i <= 30; i++) Proc(100 + i, "p" + i, 0, 1, null, rssKb: 1000 + i);
        _id.Snapshot(T0);
        Remove(130);
        _id.Record(Kill(pid: 130, name: "p30", uid: 0));
        Assert.Equal("snapshot", _id.Resolve(Kill(pid: 130, name: "p30", uid: 0)).IdentifiedBy);
        Remove(101);
        _id.Record(Kill(pid: 101, name: "p1", uid: 0, at: "2026-12-10T12:15:09+0000"));
        Assert.Null(_id.Resolve(Kill(pid: 101, name: "p1", uid: 0, at: "2026-12-10T12:15:09+0000")).IdentifiedBy);
    }

    [Fact]
    public void The_monitor_snapshots_only_while_the_effective_status_is_not_ok()
    {
        Proc(4978, "bash", 0, 1, DockerScope);
        var script = new Queue<Sample>([SampleBuilder.Make(availablePct: 50), SampleBuilder.Make(availablePct: 50), SampleBuilder.Make(availablePct: 5)]);
        var monitor = new HealthMonitor(() => script.Count > 1 ? script.Dequeue() : script.Peek(), Thresholds.Default,
            new PeakRing(100), _time, 5, killIdentifier: _id);

        monitor.Tick();
        monitor.Tick();
        Assert.Null(_id.SnapshotAt);

        _time.Advance(TimeSpan.FromSeconds(1));
        monitor.Tick();
        Assert.Equal(_time.GetUtcNow(), _id.SnapshotAt);
    }

    [Fact]
    public void The_earlyoom_payload_carries_identity_and_nulls_for_unknowns()
    {
        Proc(900, "containerd-shim", 0, 1, "/system.slice/containerd.service");
        Proc(4978, "bash", 0, 900, DockerScope);
        _id.Record(Kill());
        var journal = $"{At} vm earlyoom[512]: sending SIGTERM to process 4978 uid 0 \"bash\": badness 905, VmRSS 1661 MiB\n"
            + "2026-12-10T12:15:07+0000 vm earlyoom[512]: sending SIGKILL to process 77 \"gone\": VmRSS 5 MiB";
        using var d = JsonDocument.Parse(JsonOut.Write(w => EarlyOomPayload.Write(w, "active", null, journal, "following", _id.Resolve)));
        var kills = d.RootElement.GetProperty("kills");
        var a = kills[0];
        Assert.Equal(0, a.GetProperty("uid").GetInt32());
        Assert.Equal("root", a.GetProperty("user").GetString());
        Assert.Equal(900, a.GetProperty("ppid").GetInt32());
        Assert.Equal("containerd-shim", a.GetProperty("parent").GetString());
        Assert.Equal(DockerScope, a.GetProperty("cgroup").GetString());
        Assert.StartsWith("docker-", a.GetProperty("unit").GetString());
        Assert.Equal("eff86e7b774b", a.GetProperty("container_id").GetString());
        Assert.Equal("live", a.GetProperty("identified_by").GetString());
        var b = kills[1];
        foreach (var name in new[] { "uid", "user", "ppid", "parent", "cgroup", "unit", "container_id", "identified_by" })
            Assert.Equal(JsonValueKind.Null, b.GetProperty(name).ValueKind);
    }

    [Fact]
    public void The_earlyoom_payload_without_an_identifier_has_null_identity_fields_but_keeps_the_log_uid()
    {
        var journal = $"{At} vm earlyoom[512]: sending SIGTERM to process 4978 uid 1000 \"bash\": VmRSS 1 MiB";
        using var d = JsonDocument.Parse(JsonOut.Write(w => EarlyOomPayload.Write(w, "active", null, journal, "read")));
        var k = d.RootElement.GetProperty("kills")[0];
        Assert.Equal(1000, k.GetProperty("uid").GetInt32());
        Assert.Equal(JsonValueKind.Null, k.GetProperty("user").ValueKind);
        Assert.Equal(JsonValueKind.Null, k.GetProperty("identified_by").ValueKind);
    }

    [Fact]
    public void The_health_payload_has_last_kill_at_or_null()
    {
        var sample = SampleBuilder.Make();
        HealthReport Report(string? at) => new(HealthStatus.Ok, HealthStatus.Ok, null, [], sample, null, false, at);
        using var some = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, Report(At))));
        Assert.Equal(At, some.RootElement.GetProperty("last_kill_at").GetString());
        using var none = JsonDocument.Parse(JsonOut.Write(w => HealthPayload.Write(w, Report(null))));
        Assert.Equal(JsonValueKind.Null, none.RootElement.GetProperty("last_kill_at").ValueKind);
    }

    [Fact]
    public void Health_service_reads_last_kill_at_from_the_supplied_function_and_survives_a_throwing_one()
    {
        var reader = new MetricsReader(new ProcFs(Path.Combine(Fixture.Dir, "root")));
        var sampler = new Sampler(reader, _time, sleep: d => _time.Advance(d));
        Assert.Equal(At, new HealthService(sampler, Thresholds.Default, null, () => At).Check().LastKillAt);
        Assert.Null(new HealthService(sampler, Thresholds.Default, null).Check().LastKillAt);
        Assert.Null(new HealthService(sampler, Thresholds.Default, null, () => throw new InvalidOperationException()).Check().LastKillAt);
    }
}

public class KillParsingTests
{
    [Fact]
    public void The_kill_parser_keeps_the_uid_when_present()
    {
        var kills = EarlyOomLogParser.Parse(
            "2026-12-10T12:15:06+0000 vm earlyoom[512]: sending SIGTERM to process 4978 uid 0 \"bash\": badness 905, VmRSS 1661 MiB\n"
            + "2026-12-10T12:15:07+0000 vm earlyoom[512]: sending SIGTERM to process 2222 \"old\": badness 800, VmRSS 15 MiB\n"
            + "2026-12-10T12:15:08+0000 vm earlyoom[512]: sending SIGTERM to process 3 uid x \"bad\": badness 800");
        Assert.Equal(0, kills[0].Uid);
        Assert.Null(kills[1].Uid);
        Assert.Null(kills[2].Uid);
        Assert.Equal("bad", kills[2].Name);
    }

    [Fact]
    public void The_fixture_uids_are_parsed()
    {
        var kills = EarlyOomLogParser.Parse(Fixture.Read("earlyoom-journal.txt"));
        Assert.Equal(1000, kills[0].Uid);
        Assert.Null(kills[2].Uid);
        Assert.Equal(0, kills[3].Uid);
    }

    [Theory]
    [InlineData("/system.slice/docker-eff86e7b774b0123456789abcdef0123456789abcdef0123456789abcdef0123.scope", "docker-eff86e7b774b0123456789abcdef0123456789abcdef0123456789abcdef0123.scope")]
    [InlineData("/user.slice/user-1002.slice/user@1002.service/app.slice/claude-rc.service", "claude-rc.service")]
    [InlineData("/user.slice/user-1000.slice/session-3.scope", "session-3.scope")]
    [InlineData("/system.slice/ssh.service", "ssh.service")]
    [InlineData("/user.slice/user-1000.slice/user@1000.service", "user@1000.service")]
    [InlineData("/user.slice/user-1000.slice", null)]
    [InlineData("/", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Unit_is_the_last_service_or_scope_segment(string? path, string? expected) =>
        Assert.Equal(expected, CgroupParser.Unit(path));

    [Fact]
    public void Passwd_parsing_maps_uids_skips_junk_and_keeps_the_first_entry()
    {
        var map = PasswdParser.Parse("# c\nroot:x:0:0:r:/root:/bin/sh\n\nbroken\nbad:x:abc:1\nalice:x:1000:1000\nalias:x:1000:1000:::\nshort:x\n");
        Assert.Equal("root", map[0]);
        Assert.Equal("alice", map[1000]);
        Assert.Equal(2, map.Count);
        Assert.Empty(PasswdParser.Parse(null));
        Assert.Empty(PasswdParser.Parse(""));
    }

    [Fact]
    public void Proc_status_parser_reads_ppid_and_the_real_uid()
    {
        var s = ProcStatusParser.Parse("Name:\tbash\nPPid:\t900\nUid:\t1000\t0\t0\t0\nVmRSS:\t10 kB\n")!;
        Assert.Equal(900, s.PPid);
        Assert.Equal(1000, s.Uid);
        var none = ProcStatusParser.Parse("Name:\tx\nUid:\tabc\n")!;
        Assert.Null(none.PPid);
        Assert.Null(none.Uid);
    }
}
