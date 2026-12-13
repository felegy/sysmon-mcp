using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class ContainerReaderTests
{
    private static readonly string A = new('a', 64);
    private static readonly string B = new('b', 64);

    private static ContainerSnapshot Read() => new ContainerReader(new ProcFs(Path.Combine(Fixture.Dir, "root"))).Read();

    private static ContainerUsage Row(string id) => Read().Containers.Single(c => c.Id == id);

    [Fact]
    public void Finds_containers_and_the_daemon_only()
    {
        var s = Read();
        Assert.Equal(2, s.CgroupVersion);
        Assert.Null(s.Note);
        Assert.Equal(
            [
                "888888888888", "999999999999", "aaaaaaaaaaaa", "bbbbbbbbbbbb", "build:rootlessbuild0123456789", "build:trq5zxs3kpcbxshcy6ksa5n3m",
                "cccccccccccc", "containerd.service@uid1001", "docker.service", "docker.service@uid1001", "eeeeeeeeeeee",
            ],
            s.Containers.Select(c => c.Id).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("build:trq5zxs3kpcbxshcy6ksa5n3m", "build", "docker", "/system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m")]
    [InlineData("aaaaaaaaaaaa", "container", "docker", "/system.slice/docker-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.scope")]
    [InlineData("cccccccccccc", "container", "podman", "/machine.slice/libpod-cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc.scope")]
    [InlineData("eeeeeeeeeeee", "container", "containerd", "/kubepods.slice/kubepods-burstable.slice/kubepods-burstable-pod1234_5678.slice/cri-containerd-eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee.scope")]
    [InlineData("docker.service", "daemon", "docker", "/system.slice/docker.service")]
    public void Kind_runtime_and_path(string id, string kind, string runtime, string cgroup)
    {
        var r = Row(id);
        Assert.Equal(kind, r.Kind);
        Assert.Equal(runtime, r.Runtime);
        Assert.Equal(cgroup, r.Cgroup);
    }

    [Fact]
    public void Depth_limit_hides_deeper_scopes_and_rootless_depth_is_found()
    {
        var ids = Read().Containers.Select(c => c.Id).ToList();
        Assert.DoesNotContain("dddddddddddd", ids); // level 7
        Assert.Contains("eeeeeeeeeeee", ids); // level 4
        Assert.Contains("999999999999", ids); // rootless podman, level 5
        Assert.Contains("888888888888", ids); // rootless docker, level 5
    }

    [Theory]
    [InlineData("user.slice/user-1001.slice/user@1001.service/user.slice/docker-")]
    [InlineData("user.slice/user-1001.slice/user@1001.service/app.slice/docker-")]
    public void Rootless_docker_scopes_below_the_user_manager_are_found_at_that_depth(string prefix)
    {
        using var t = new TempCgroup();
        t.Dir(prefix + new string('7', 64) + ".scope");
        var c = Assert.Single(t.Read().Containers, c => c.Kind == "container");
        Assert.Equal(("777777777777", "docker"), (c.Id, c.Runtime));
        Assert.Equal("/" + prefix + new string('7', 64) + ".scope", c.Cgroup);
    }

    [Fact]
    public void Depth_6_is_found_and_depth_7_is_not()
    {
        using var t = new TempCgroup();
        var six = t.Dir("a.slice/b.slice/c.slice/d.slice/e.slice/docker-" + new string('1', 64) + ".scope");
        t.Dir("a.slice/b.slice/c.slice/d.slice/e.slice/f.slice/docker-" + new string('2', 64) + ".scope");
        Assert.Equal(["111111111111"], t.Read().Containers.Select(c => c.Id));
        Assert.Null(t.Read().Note);
        Assert.True(Directory.Exists(six));
    }

    [Fact]
    public void Rootless_rows_and_user_daemons_have_uid_suffixed_ids()
    {
        Assert.Equal("/user.slice/user-1000.slice/user@1000.service/user.slice/libpod-" + new string('9', 64) + ".scope", Row("999999999999").Cgroup);
        Assert.Equal("podman", Row("999999999999").Runtime);
        var d = Row("docker.service@uid1001");
        Assert.Equal(("daemon", "docker", "/user.slice/user-1001.slice/user@1001.service/app.slice/docker.service"), (d.Kind, d.Runtime, d.Cgroup));
        var c = Row("containerd.service@uid1001");
        Assert.Equal(("daemon", "containerd"), (c.Kind, c.Runtime));
        Assert.Equal("/system.slice/docker.service", Row("docker.service").Cgroup);
    }

    [Fact]
    public void Rootless_build_scope_is_a_build_row()
    {
        var b = Row("build:rootlessbuild0123456789");
        Assert.Equal(("build", "docker"), (b.Kind, b.Runtime));
        Assert.Equal(50331648, b.MemoryCurrentBytes);
    }

    [Fact]
    public void Memory_split_comes_from_memory_stat_anon_and_file_only()
    {
        var a = Row("aaaaaaaaaaaa");
        Assert.Equal(1073741824, a.MemoryAnonBytes); // anon_thp must not be taken for anon
        Assert.Equal(536870912, a.MemoryFileBytes);  // nor file_mapped for file
        var b = Row("bbbbbbbbbbbb");
        Assert.Null(b.MemoryAnonBytes);
        Assert.Null(b.MemoryFileBytes);
    }

    [Fact]
    public void Cpu_limit_and_throttling_come_from_cpu_max_and_cpu_stat()
    {
        var a = Row("aaaaaaaaaaaa");
        Assert.Equal((2.0, 200L, 50L, 1500000L), (a.CpuMaxCores, a.CpuNrPeriods, a.CpuNrThrottled, a.CpuThrottledUsec));
        var b = Row("bbbbbbbbbbbb"); // cpu.stat with usage_usec only, no cpu.max
        Assert.Equal((((double?)null), ((long?)null), ((long?)null), ((long?)null)), (b.CpuMaxCores, b.CpuNrPeriods, b.CpuNrThrottled, b.CpuThrottledUsec));
        var c = Row("cccccccccccc"); // "max 100000", no cpu.stat
        Assert.Equal(((double?)null, (long?)null), (c.CpuMaxCores, c.CpuNrThrottled));
    }

    [Theory]
    [InlineData("200000 100000\n", 2.0)]
    [InlineData("50000 100000", 0.5)]
    [InlineData("max 100000\n", null)]
    [InlineData("100000", 1.0)]
    [InlineData("100000 0", null)]
    [InlineData("abc def", null)]
    [InlineData("1 2 3", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Cpu_max_parses_quota_over_period(string? content, double? expected) =>
        Assert.Equal(expected, CgroupFileParser.CpuMaxCores(content));

    [Fact]
    public void A_partial_or_garbage_memory_stat_gives_nulls_per_field()
    {
        using var t = new TempCgroup();
        var d1 = t.Dir("system.slice/docker-" + new string('4', 64) + ".scope");
        File.WriteAllText(Path.Combine(d1, "memory.stat"), "anon 4096\nfile abc\n");
        var d2 = t.Dir("system.slice/docker-" + new string('5', 64) + ".scope");
        File.WriteAllText(Path.Combine(d2, "memory.stat"), "\u0000garbage");
        var rows = t.Read().Containers.ToDictionary(c => c.Id);
        Assert.Equal((4096L, (long?)null), (rows["444444444444"].MemoryAnonBytes, rows["444444444444"].MemoryFileBytes));
        Assert.Equal(((long?)null, (long?)null), (rows["555555555555"].MemoryAnonBytes, rows["555555555555"].MemoryFileBytes));
    }

    [Fact]
    public void Wide_tree_stops_at_the_directory_cap_with_a_note_and_stays_fast()
    {
        using var t = new TempCgroup();
        // 2500 app scopes under a user manager exhaust the cap; the shallow system.slice container is reached first (breadth-first).
        for (var i = 0; i < 2500; i++) t.Dir($"user.slice/user-1000.slice/user@1000.service/app.slice/app-{i:D5}.scope");
        t.Dir("system.slice/docker-" + new string('3', 64) + ".scope");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var s = t.Read();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), sw.Elapsed.ToString());
        Assert.Contains("truncated", s.Note);
        Assert.Contains("2000", s.Note);
        Assert.Equal(["333333333333"], s.Containers.Select(c => c.Id)); // breadth-first: reached before the cap
    }

    [Fact]
    public void A_tree_within_the_cap_has_no_note()
    {
        using var t = new TempCgroup();
        for (var i = 0; i < 1500; i++) t.Dir($"user.slice/app-{i:D5}.scope");
        var s = t.Read();
        Assert.Null(s.Note);
    }

    private sealed class TempCgroup : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-cg-" + Guid.NewGuid().ToString("N"));

        public TempCgroup()
        {
            Directory.CreateDirectory(Path.Combine(_root, "sys/fs/cgroup"));
            File.WriteAllText(Path.Combine(_root, "sys/fs/cgroup/cgroup.controllers"), "memory\n");
        }

        public string Dir(string relative) => Directory.CreateDirectory(Path.Combine(_root, "sys/fs/cgroup", relative)).FullName;

        /// <summary>Puts pid 101 (comm "init") into the cgroup directory.</summary>
        public void Pid101(string relative)
        {
            File.WriteAllText(Path.Combine(Dir(relative), "cgroup.procs"), "101\n");
            Directory.CreateDirectory(Path.Combine(_root, "proc/101"));
            File.WriteAllText(Path.Combine(_root, "proc/101/comm"), "init\n");
        }

        public ContainerSnapshot Read() => new ContainerReader(new ProcFs(_root)).Read();

        public void Dispose() => Directory.Delete(_root, true);
    }

    private static string Podman => $"user.slice/user-1000.slice/user@1000.service/user.slice/libpod-{A}.scope";

    [Fact]
    public void Rootless_podman_main_process_is_found_in_container_init()
    {
        using var t = new TempCgroup();
        t.Dir($"{Podman}/container"); // empty: no-internal-process rule
        t.Pid101($"{Podman}/container/init");
        Assert.Equal("init", t.Read().Containers.Single().MainProcess);
    }

    [Fact]
    public void Main_process_search_is_breadth_first_and_stops_at_the_depth_bound()
    {
        using var t = new TempCgroup();
        t.Pid101($"{Podman}/a/b/c"); // depth 3: found
        Assert.Equal("init", t.Read().Containers.Single().MainProcess);

        using var deep = new TempCgroup();
        deep.Pid101($"{Podman}/a/b/c/d"); // depth 4: beyond the bound
        Assert.Null(deep.Read().Containers.Single().MainProcess);
    }

    [Fact]
    public void Main_process_search_examines_at_most_16_directories()
    {
        using var within = new TempCgroup();
        for (var i = 0; i < 15; i++) within.Dir($"{Podman}/d{i:D2}");
        within.Pid101($"{Podman}/d15"); // 16th directory: examined
        Assert.Equal("init", within.Read().Containers.Single().MainProcess);

        using var beyond = new TempCgroup();
        for (var i = 0; i < 16; i++) beyond.Dir($"{Podman}/d{i:D2}");
        beyond.Pid101($"{Podman}/d16"); // 17th: not examined
        Assert.Null(beyond.Read().Containers.Single().MainProcess);

        using var nested = new TempCgroup();
        for (var i = 0; i < 16; i++) nested.Dir($"{Podman}/d{i:D2}");
        nested.Pid101($"{Podman}/d00/x"); // depth 2 but the 17th directory in breadth-first order
        Assert.Null(nested.Read().Containers.Single().MainProcess);
    }

    [Fact]
    public void Full_container_reads_every_counter()
    {
        var r = Row("aaaaaaaaaaaa");
        Assert.Equal(1610612736, r.MemoryCurrentBytes);
        Assert.Equal(2147483648, r.MemoryPeakBytes);
        Assert.Null(r.MemoryMaxBytes); // "max"
        Assert.Equal(1610612736 * 100.0 / (16132792L * 1024), r.MemoryPctOfHost!.Value, 6);
        Assert.Equal(0, r.OomEvents);
        Assert.Equal(0, r.OomKills);
        Assert.Equal(42, r.Pids);
        Assert.Equal(12345678, r.CpuUsageUsec);
        Assert.Equal(1048576 + 3145728, r.IoReadBytes);
        Assert.Equal(2097152, r.IoWriteBytes);
        Assert.Equal(1.5, r.CpuPsi!.Some!.Avg10);
        Assert.Equal(1.25, r.MemoryPsi!.Full!.Avg10);
        Assert.Equal(0.05, r.IoPsi!.Full!.Avg10);
        Assert.Equal("java", r.MainProcess);
    }

    [Fact]
    public void Second_container_has_limit_oom_missing_peak_and_child_process()
    {
        var r = Row("bbbbbbbbbbbb");
        Assert.Equal(1073741824, r.MemoryMaxBytes);
        Assert.Null(r.MemoryPeakBytes);
        Assert.Equal(3, r.OomEvents);
        Assert.Equal(2, r.OomKills);
        Assert.Null(r.IoReadBytes);
        Assert.Null(r.CpuPsi);
        Assert.Equal("node", r.MainProcess); // own cgroup.procs empty: first PID of the child cgroup
    }

    [Fact]
    public void Missing_files_give_nulls()
    {
        var r = Row("cccccccccccc");
        Assert.Equal(104857600, r.MemoryCurrentBytes);
        Assert.Null(r.MemoryPeakBytes);
        Assert.Null(r.OomKills);
        Assert.Null(r.CpuUsageUsec);
        Assert.Null(r.IoWriteBytes);
        Assert.Null(r.MemoryPsi);
        Assert.Null(r.MainProcess);
    }

    [Fact]
    public void Build_row_reads_counters_and_an_empty_io_stat_is_zero_not_null()
    {
        var r = Row("build:trq5zxs3kpcbxshcy6ksa5n3m");
        Assert.Equal(268435456, r.MemoryCurrentBytes);
        Assert.Equal(3, r.Pids);
        Assert.Equal(5000000, r.CpuUsageUsec);
        Assert.Equal(0, r.IoReadBytes);
        Assert.Equal(0, r.IoWriteBytes);
        Assert.Equal("cc1", r.MainProcess);
    }

    [Theory]
    [InlineData("system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m", "trq5zxs3kpcbxshcy6ksa5n3m")]
    [InlineData("user.slice:docker:abcdefghij0123456789", "abcdefghij0123456789")]
    [InlineData("system.slice:docker:abcdefghij012345678", null)] // 19 chars
    [InlineData("system.slice:docker:abcdefghij0123456789abcdefghij012", null)] // 33 chars
    [InlineData("system.slice:docker:TRQ5ZXS3KPCBXSHCY6KSA5N3M", null)]
    [InlineData("system.slice:crio:trq5zxs3kpcbxshcy6ksa5n3m", null)]
    [InlineData(":docker:trq5zxs3kpcbxshcy6ksa5n3m", null)]
    [InlineData("a:b:docker:trq5zxs3kpcbxshcy6ksa5n3m", null)]
    [InlineData("docker.service", null)]
    public void IdentifyBuild_accepts_only_the_docker_prefix_and_a_plain_id(string name, string? expected) =>
        Assert.Equal(expected, CgroupParser.IdentifyBuild(name));

    [Fact]
    public void Main_process_comes_from_comm_only()
    {
        Assert.Equal("dockerd", Row("docker.service").MainProcess);
    }

    [Fact]
    public void Cgroup_v1_and_missing_root_give_a_note()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-cg-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var none = new ContainerReader(new ProcFs(dir)).Read();
            Assert.Null(none.CgroupVersion);
            Assert.Empty(none.Containers);
            Assert.Contains("cgroup v1 is not supported", none.Note, StringComparison.Ordinal);

            Directory.CreateDirectory(Path.Combine(dir, "sys/fs/cgroup/memory/docker", A));
            var v1 = new ContainerReader(new ProcFs(dir)).Read();
            Assert.Equal(1, v1.CgroupVersion);
            Assert.Empty(v1.Containers);
            Assert.NotNull(v1.Note);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Symlinked_directories_are_not_followed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-cg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cg = Path.Combine(dir, "sys/fs/cgroup");
            Directory.CreateDirectory(Path.Combine(dir, "elsewhere", $"docker-{B}.scope"));
            Directory.CreateDirectory(cg);
            File.WriteAllText(Path.Combine(cg, "cgroup.controllers"), "memory\n");
            Directory.CreateSymbolicLink(Path.Combine(cg, "link.slice"), Path.Combine(dir, "elsewhere"));
            Assert.Empty(new ContainerReader(new ProcFs(dir)).Read().Containers);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class CgroupFileParserTests
{
    [Theory]
    [InlineData("123\n", 123L)]
    [InlineData("max\n", null)]
    [InlineData("", null)]
    [InlineData("-5", null)]
    [InlineData("12abc", null)]
    [InlineData(null, null)]
    public void Counter(string? text, long? expected) => Assert.Equal(expected, CgroupFileParser.Counter(text));

    [Fact]
    public void Keyed_picks_the_exact_key()
    {
        const string events = "low 0\nhigh 1\nmax 2\noom 3\noom_kill 4\n";
        Assert.Equal(3, CgroupFileParser.Keyed(events, "oom"));
        Assert.Equal(4, CgroupFileParser.Keyed(events, "oom_kill"));
        Assert.Null(CgroupFileParser.Keyed(events, "nope"));
        Assert.Null(CgroupFileParser.Keyed("oom abc\n", "oom"));
        Assert.Null(CgroupFileParser.Keyed(null, "oom"));
    }

    [Fact]
    public void IoBytes_sums_all_devices_and_skips_bad_fields()
    {
        var (r, w) = CgroupFileParser.IoBytes("8:0 rbytes=10 wbytes=20 rios=1\n9:0 rbytes=5 wbytes=x\n\n");
        Assert.Equal(15, r);
        Assert.Equal(20, w);
        Assert.Equal((0, 0), CgroupFileParser.IoBytes(""));
        Assert.Equal((0, 0), CgroupFileParser.IoBytes("\n"));
        Assert.Equal((null, null), CgroupFileParser.IoBytes("8:0 rios=1\n"));
        Assert.Equal((null, null), CgroupFileParser.IoBytes(null));
    }

    [Theory]
    [InlineData("12\n13\n", 12)]
    [InlineData("\n7", 7)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    [InlineData("0", null)]
    public void FirstPid(string text, int? expected) => Assert.Equal(expected, CgroupFileParser.FirstPid(text));
}
