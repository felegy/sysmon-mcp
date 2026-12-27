using System.Text;
using SysMon.Events;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Events;

public sealed class EventStoreTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sysmon-events-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);
    private readonly List<string> _warnings = [];

    public EventStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string File_ => Path.Combine(_dir, EventStore.FileName);

    private EventStore Create(string? dir = "", TimeSpan? retention = null, long maxBytes = EventStore.DefaultMaxBytes) =>
        new(dir == "" ? _dir : dir, _time, (m, d) => _warnings.Add(m + ": " + d), retention, maxBytes);

    private SysEvent Status(string to = "warn", string from = "ok", string? reason = null) =>
        new(_time.GetUtcNow(), SysEvent.StatusKind, from, to, [reason ?? "RAM available 9% (< 10%)"], null, Snapshot());

    private SysEvent Kill(int pid = 42, string? at = "2026-12-10T12:00:00+0000") =>
        new(_time.GetUtcNow(), SysEvent.KillKind, null, null, null,
            new EventKill(at, "SIGTERM", pid, "chrome", 1661, 1000, "alice", 900, "bash", "/system.slice/docker-eff86e7b774b.scope", "docker-eff86e7b774b.scope", "eff86e7b774b", "live"),
            Snapshot());

    private static EventSnapshot Snapshot() => new(8.5, 40.2, 12.34, 3.1, null, 0.5,
        [new EventProcess(7, "java", 1000, 2048, "eff86e7b774b", "docker-eff86e7b774b.scope"), new EventProcess(8, "bash", null, 12, null, null)],
        [new EventContainer("eff86e7b774b", "container", 2048.5, 150.2, 1.5, 0)]);

    private static bool Record(EventStore s, SysEvent e) => s.Record(() => e);

    [Fact]
    public void Events_round_trip_through_the_file_and_a_restart_reloads_them()
    {
        var a = Create();
        Assert.True(a.Persistent);
        Record(a, Status());
        _time.Advance(TimeSpan.FromSeconds(5));
        Record(a, Kill());

        var b = Create();
        Assert.True(b.Persistent);
        var events = b.Query(TimeSpan.FromHours(1), null, 10);
        Assert.Equal(["kill", "status"], events.Select(e => e.Kind));
        var status = events[1];
        Assert.Equal(("ok", "warn"), (status.From, status.To));
        Assert.Equal(["RAM available 9% (< 10%)"], status.Reasons);
        Assert.Equal(T0, status.At);
        Assert.Equal(12.34, status.Snapshot.PsiMemorySomeAvg10);
        Assert.Null(status.Snapshot.PsiIoFullAvg10);
        Assert.Equal(2, status.Snapshot.TopProcesses.Count);
        Assert.Equal("docker-eff86e7b774b.scope", status.Snapshot.TopProcesses[0].Unit);
        Assert.Equal(150.2, status.Snapshot.TopContainers[0].CpuPct);
        var kill = events[0].Kill!;
        Assert.Equal(("chrome", "alice", "live", "eff86e7b774b"), (kill.Name, kill.User, kill.IdentifiedBy, kill.ContainerId));
        Assert.Equal(1661, kill.RssMib);
        Assert.Empty(_warnings);
    }

    [Fact]
    public void Each_event_is_one_json_line()
    {
        var s = Create();
        Record(s, Status(reason: "line\nbreak \"quoted\" é"));
        var lines = File.ReadAllLines(File_);
        var line = Assert.Single(lines);
        Assert.StartsWith("{\"at\":\"2026-12-10T12:00:00.000Z\",\"kind\":\"status\"", line);
        Assert.Equal(["line\nbreak \"quoted\" é"], Create().Query(TimeSpan.FromHours(1), null, 5)[0].Reasons);
    }

    [Fact]
    public void The_file_never_holds_a_command_line_or_environment()
    {
        var s = Create();
        Record(s, Kill());
        var text = File.ReadAllText(File_);
        Assert.DoesNotContain("cmdline", text);
        Assert.DoesNotContain("environ", text);
    }

    [Fact]
    public void Malformed_and_expired_lines_are_skipped_on_load_and_the_file_is_cleaned()
    {
        var good = Create();
        Record(good, Status());
        var goodLine = File.ReadAllText(File_);
        File.WriteAllText(File_,
            "not json\n\n{\"at\":\"2026-12-10T12:00:00Z\"}\n[1,2]\n{\"at\":\"bad\",\"kind\":\"status\"}\n"
            + "{\"at\":\"2026-12-10T12:00:00Z\",\"kind\":\"kill\",\"kill\":null}\n"
            + "{\"at\":\"2026-12-01T12:00:00.000Z\",\"kind\":\"status\",\"from\":\"ok\",\"to\":\"warn\",\"reasons\":[],\"kill\":null,\"snapshot\":{},\"dropped\":0}\n"
            + goodLine + "{\"at\":\"2026-12-10T12:00");
        var s = Create();
        Assert.Equal(1, s.Count);
        Assert.Equal("warn", s.Query(TimeSpan.FromHours(1), null, 5)[0].To);
        Assert.Equal(goodLine, File.ReadAllText(File_)); // rewritten without the garbage
        Assert.Empty(_warnings);
    }

    [Fact]
    public void A_huge_file_is_read_only_up_to_the_cap_and_loses_a_cut_first_line()
    {
        var s = Create(maxBytes: 4096);
        for (var i = 0; i < 3; i++) Record(s, Status());
        var one = File.ReadAllBytes(File_).Length / 3;
        // 200 KiB of old garbage in front: only the tail (2 x cap) is read.
        File.WriteAllBytes(File_, [.. Encoding.UTF8.GetBytes(new string('x', 200_000) + "\n"), .. File.ReadAllBytes(File_)]);
        var reloaded = Create(maxBytes: 4096);
        Assert.Equal(3, reloaded.Count);
        Assert.True(new FileInfo(File_).Length <= 3 * one + 1);
    }

    [Fact]
    public void Retention_prunes_old_events_from_the_query_and_the_file_at_the_next_hourly_compaction()
    {
        var s = Create(retention: TimeSpan.FromHours(2));
        Record(s, Status("warn"));
        _time.Advance(TimeSpan.FromMinutes(90));
        Record(s, Status("critical", "warn"));
        Assert.Equal(2, s.Count);
        Assert.Equal(2, File.ReadAllLines(File_).Length);

        _time.Advance(TimeSpan.FromMinutes(70)); // first event is 160 min old, the second 70; the last check was 70 min ago
        Assert.Equal(["critical"], s.Query(TimeSpan.FromHours(2), null, 10).Select(e => e.To));

        Record(s, Status("ok", "critical")); // more than an hour since the last compaction and an expired event: rewrite
        Assert.Equal(2, s.Count);
        Assert.Equal(2, File.ReadAllLines(File_).Length);
        Assert.DoesNotContain("\"to\":\"warn\"", File.ReadAllText(File_).Replace("\"from\":\"warn\"", ""));
    }

    [Fact]
    public void The_default_retention_is_at_least_24_hours()
    {
        Assert.True(EventStore.DefaultRetention >= TimeSpan.FromHours(24));
        var s = Create();
        Record(s, Status());
        _time.Advance(TimeSpan.FromHours(23));
        Assert.Single(s.Query(TimeSpan.FromHours(24), null, 5));
        _time.Advance(TimeSpan.FromHours(30));
        Assert.Empty(s.Query(TimeSpan.FromDays(10), null, 5));
    }

    [Fact]
    public void The_size_cap_compacts_to_three_quarters_by_dropping_the_oldest_and_leaves_no_temp_file()
    {
        var s = Create(maxBytes: 8192);
        for (var i = 0; i < 40; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(10));
            Record(s, Status(reason: "reason " + i));
            Assert.True(new FileInfo(File_).Length <= 8192 + 2048);
        }

        Assert.True(s.Count < 40);
        var onDisk = File.ReadAllLines(File_);
        Assert.Equal(s.Count, onDisk.Length);
        var newest = s.Query(TimeSpan.FromHours(1), null, 1)[0];
        Assert.Equal(["reason 39"], newest.Reasons);
        Assert.False(File.Exists(File_ + ".tmp"));
        var reloaded = Create(maxBytes: 8192);
        Assert.Equal(s.Count, reloaded.Count);
    }

    [Fact]
    public void The_rate_limit_drops_the_excess_and_the_next_event_reports_it()
    {
        var s = Create();
        var built = 0;
        var accepted = 0;
        for (var i = 0; i < 70; i++)
            if (s.Record(() => { built++; return Status(); })) accepted++;
        Assert.Equal(60, accepted);
        Assert.Equal(60, built); // a dropped event does not even build its snapshot
        Assert.Equal(10, s.DroppedTotal);

        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.True(Record(s, Status("critical", "warn")));
        var newest = s.Query(TimeSpan.FromHours(1), null, 1)[0];
        Assert.Equal(10, newest.Dropped);
        Assert.Equal(10, s.DroppedTotal);
        Record(s, Status());
        Assert.Equal(0, s.Query(TimeSpan.FromHours(1), null, 1)[0].Dropped);
        Assert.Equal(10, Create().DroppedTotal);
    }

    [Fact]
    public void A_failing_builder_does_not_throw_and_keeps_the_dropped_count()
    {
        var s = Create();
        Assert.False(s.Record(() => throw new InvalidOperationException()));
        Assert.Equal(0, s.Count);
    }

    [Fact]
    public void No_directory_means_memory_only_without_a_warning_and_with_the_same_bounds()
    {
        var s = Create(null, maxBytes: 4096);
        Assert.False(s.Persistent);
        for (var i = 0; i < 30; i++) Record(s, Status(reason: "r" + i));
        Assert.True(s.Count is > 0 and < 30);
        Assert.Equal(["r29"], s.Query(TimeSpan.FromHours(1), null, 1)[0].Reasons);
        Assert.Empty(_warnings);
        Assert.Empty(Directory.GetFiles(_dir));
    }

    [Fact]
    public void A_missing_directory_or_a_file_in_its_place_warns_once_and_falls_back_to_memory()
    {
        var missing = Create(Path.Combine(_dir, "nope"));
        Assert.False(missing.Persistent);
        Record(missing, Status());
        Assert.Equal(1, missing.Count);
        Assert.Single(_warnings);

        _warnings.Clear();
        var notDir = Path.Combine(_dir, "afile");
        File.WriteAllText(notDir, "x");
        Assert.False(Create(notDir).Persistent);
        Assert.Single(_warnings);
    }

    [Fact]
    public void A_read_only_directory_falls_back_to_memory()
    {
        if (Environment.UserName == "root") return; // root ignores the mode
        File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var s = Create();
            Assert.False(s.Persistent);
            Assert.Single(_warnings);
            Record(s, Status());
            Assert.Equal(1, s.Count);
        }
        finally
        {
            File.SetUnixFileMode(_dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void After_a_failed_write_the_file_is_retried_and_gets_the_events_it_missed()
    {
        var s = Create();
        Record(s, Status(reason: "before"));
        // A directory in the file's place fails every write, also for root.
        File.Move(File_, File_ + ".aside");
        Directory.CreateDirectory(Path.Combine(File_, "x"));
        Record(s, Status(reason: "missed"));
        Assert.False(s.Persistent);
        Assert.Single(_warnings);

        _time.Advance(EventStore.RetryEvery); // still broken: one more quiet try
        Record(s, Status(reason: "missed too"));
        Assert.False(s.Persistent);
        Assert.Single(_warnings);

        Directory.Delete(File_, recursive: true);
        Record(s, Status(reason: "too early"));
        Assert.False(s.Persistent);
        _time.Advance(EventStore.RetryEvery);
        Record(s, Status(reason: "after"));
        Assert.True(s.Persistent);

        Assert.Equal(["after", "too early", "missed too", "missed", "before"],
            Create().Query(TimeSpan.FromHours(1), null, 10).Select(e => e.Reasons![0]));
    }

    [Fact]
    public void Query_filters_by_kind_window_and_limit_newest_first()
    {
        var s = Create();
        Record(s, Status("warn"));
        _time.Advance(TimeSpan.FromMinutes(10));
        Record(s, Kill(1));
        _time.Advance(TimeSpan.FromMinutes(10));
        Record(s, Status("ok", "warn"));
        _time.Advance(TimeSpan.FromMinutes(10));
        Record(s, Kill(2, "2026-12-10T12:30:00+0000"));

        Assert.Equal([2, 1], s.Query(TimeSpan.FromHours(1), "kill", 10).Select(e => e.Kill!.Pid));
        Assert.Equal(["ok", "warn"], s.Query(TimeSpan.FromHours(1), "status", 10).Select(e => e.To));
        Assert.Equal(3, s.Query(TimeSpan.FromHours(1), null, 3).Count);
        Assert.Equal(2, s.Query(TimeSpan.FromMinutes(15), null, 10).Count);
        Assert.Equal(4, s.Query(TimeSpan.FromDays(30), null, 10).Count);
    }

    [Fact]
    public void Service_events_round_trip_and_the_kind_filter_selects_them()
    {
        var a = Create();
        Record(a, Status("critical"));
        Record(a, new SysEvent(_time.GetUtcNow(), SysEvent.ServiceKind, null, "critical", null, null, Snapshot(),
            Service: new EventService("stop", "0.4.0")));
        _time.Advance(TimeSpan.FromSeconds(5));
        Record(a, new SysEvent(_time.GetUtcNow(), SysEvent.ServiceKind, null, "ok", null, null, Snapshot(),
            Service: new EventService("start", "0.4.0")));

        var b = Create();
        var service = b.Query(TimeSpan.FromHours(1), "service", 10);
        Assert.Equal(["start", "stop"], service.Select(e => e.Service!.Action));
        Assert.Equal(("0.4.0", "ok", (string?)null), (service[0].Service!.Version, service[0].To, service[0].From));
        Assert.Equal(2, b.Query(TimeSpan.FromHours(1), "service", 10).Count);
        Assert.Single(b.Query(TimeSpan.FromHours(1), "status", 10));
        Assert.Equal(3, b.Query(TimeSpan.FromHours(1), null, 10).Count);
    }

    [Fact]
    public void Files_written_before_the_service_kind_still_parse()
    {
        // The exact line shape of version 0.3.x: no "service" key, container rows without the memory split.
        File.WriteAllText(File_,
            "{\"at\":\"2026-12-10T11:59:00.000Z\",\"kind\":\"status\",\"from\":\"ok\",\"to\":\"warn\",\"reasons\":[\"r\"],\"kill\":null,"
            + "\"snapshot\":{\"ram_available_pct\":9.1,\"swap_free_pct\":null,\"psi_memory_some_avg10\":1,\"psi_memory_full_avg10\":0,\"psi_io_full_avg10\":null,\"psi_cpu_some_avg10\":0,"
            + "\"top_processes\":[],\"top_containers\":[{\"id\":\"eff86e7b774b\",\"kind\":\"container\",\"memory_current_mib\":10.5,\"cpu_pct\":null,\"io_read_mib_s\":null,\"io_write_mib_s\":null}]},\"dropped\":0}\n"
            + "{\"at\":\"2026-12-10T11:59:30.000Z\",\"kind\":\"service\",\"from\":null,\"to\":\"ok\"}\n"); // a service line without its object is not an event
        var s = Create();
        var e = Assert.Single(s.Query(TimeSpan.FromHours(1), null, 10));
        Assert.Equal(("status", (EventService?)null), (e.Kind, e.Service));
        Assert.Equal((10.5, (double?)null, (double?)null), (e.Snapshot.TopContainers[0].MemoryCurrentMib, e.Snapshot.TopContainers[0].MemoryAnonMib, e.Snapshot.TopContainers[0].MemoryFileMib));
    }

    [Fact]
    public void Container_memory_split_round_trips_through_the_file()
    {
        var a = Create();
        Record(a, Status() with { Snapshot = Snapshot() with { TopContainers = [new EventContainer("c1", "container", 2048, 1, 2, 3, 300.5, 1700.5)] } });
        var c = Create().Query(TimeSpan.FromHours(1), null, 1)[0].Snapshot.TopContainers[0];
        Assert.Equal((300.5, 1700.5), (c.MemoryAnonMib, c.MemoryFileMib)); // one decimal, like the other numbers
    }

    [Fact]
    public void Container_throttled_share_round_trips_through_the_file()
    {
        var a = Create();
        Record(a, Status() with { Snapshot = Snapshot() with { TopContainers = [new EventContainer("c1", "container", 2048, 1, 2, 3, CpuThrottledPct: 42.5), new EventContainer("c2", "container", 1, null, null, null)] } });
        var c = Create().Query(TimeSpan.FromHours(1), null, 1)[0].Snapshot.TopContainers;
        Assert.Equal((42.5, (double?)null), (c[0].CpuThrottledPct, c[1].CpuThrottledPct));
    }

    private static UnixFileMode Mode(string path) => System.IO.File.GetUnixFileMode(path);

    [Fact]
    public void A_new_event_file_is_private_to_its_owner()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes");
        var s = Create();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(File_)); // created empty by the open check
        Record(s, Status());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(File_));
    }

    [Fact]
    public void A_wider_existing_file_is_tightened_to_0600_when_opened()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes");
        System.IO.File.WriteAllText(File_, "");
        System.IO.File.SetUnixFileMode(File_, (UnixFileMode)Convert.ToInt32("666", 8));
        var s = Create();
        Assert.True(s.Persistent);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(File_));
        Assert.Empty(_warnings);
    }

    [Fact]
    public void The_compacted_file_and_its_temp_file_stay_0600_even_over_an_old_wide_temp_file()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Unix modes");
        var tmp = File_ + ".tmp";
        System.IO.File.WriteAllText(tmp, "stale");
        System.IO.File.SetUnixFileMode(tmp, (UnixFileMode)Convert.ToInt32("666", 8)); // Create over it would keep this mode
        var s = Create(maxBytes: 4096);
        for (var i = 0; i < 40; i++) Record(s, Status(reason: new string('x', 100)));  // forces a compaction
        Assert.False(System.IO.File.Exists(tmp));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, Mode(File_));
        Assert.True(System.IO.File.ReadAllLines(File_).Length < 40, "the file was compacted");
    }

    [Fact]
    public void UpdateKill_matches_pid_and_journal_timestamp()
    {
        var s = Create();
        Record(s, Kill(42, "2026-12-10T12:00:00+0000"));
        Assert.True(s.UpdateKill(42, "2026-12-10T12:00:00+0000", "SIGTERM"));
        Assert.False(s.UpdateKill(43, "2026-12-10T12:00:00+0000", "SIGTERM"));
        Assert.False(s.UpdateKill(42, "2026-12-10T12:00:01+0000", "SIGTERM"));
        Assert.False(s.UpdateKill(42, null, "SIGTERM"));
        Assert.True(Create().UpdateKill(42, "2026-12-10T12:00:00+0000", "SIGTERM"));
    }

    [Fact]
    public async Task Concurrent_writers_and_readers_keep_the_file_consistent()
    {
        var s = Create(retention: TimeSpan.FromDays(30));
        var tasks = Enumerable.Range(0, 4).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 12; i++)
            {
                s.Record(() => Status(reason: $"t{t}-{i}"));
                s.Query(TimeSpan.FromHours(1), null, 5);
            }
        }, TestContext.Current.CancellationToken));
        await Task.WhenAll(tasks);
        Assert.Equal(48, s.Count);
        Assert.Equal(48, File.ReadAllLines(File_).Length);
        Assert.Equal(48, Create(retention: TimeSpan.FromDays(30)).Count);
    }
}
