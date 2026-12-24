using System.Text.Json;
using System.Threading.Channels;
using SysMon.Events;
using SysMon.Hooks;
using SysMon.Hosting;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Payloads;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

internal static class KernelLines
{
    public const string ScopeId = "6782d927aa7ea9b083d264c3d660328260b543146f9ffae73adfdf13ddf01bf0";
    public const string Scope = "/system.slice/docker-" + ScopeId + ".scope";

    // The exact lines measured on the VM (journalctl -k, short-iso).
    public const string Invoked = "2026-12-13T06:59:11+00:00 felegy-ai-dev kernel: python invoked oom-killer: gfp_mask=0xcc0(GFP_KERNEL), order=0, oom_score_adj=0";
    public const string MemcgOomKill = "2026-12-13T06:59:11+00:00 felegy-ai-dev kernel: oom-kill:constraint=CONSTRAINT_MEMCG,nodemask=(null),cpuset=docker-" + ScopeId + ".scope,mems_allowed=0,oom_memcg=" + Scope + ",task_memcg=" + Scope + ",task=python,pid=23508,uid=0";
    public const string MemcgKilled = "2026-12-13T06:59:11+00:00 felegy-ai-dev kernel: Memory cgroup out of memory: Killed process 23508 (python) total-vm:420980kB, anon-rss:203776kB, file-rss:4216kB, shmem-rss:0kB, UID:0 pgtables:456kB oom_score_adj:0";

    public const string GlobalOomKill = "2026-12-13T07:10:00+0000 vm kernel: oom-kill:constraint=CONSTRAINT_NONE,nodemask=(null),cpuset=/,mems_allowed=0,global_oom,task_memcg=/user.slice/user-1002.slice/session-3.scope,task=foo,pid=123,uid=1002";
    public const string GlobalKilled = "2026-12-13T07:10:00+0000 vm kernel: Out of memory: Killed process 123 (foo) total-vm:2048000kB, anon-rss:1048576kB, file-rss:1024kB, shmem-rss:0kB, UID:1002 pgtables:3000kB oom_score_adj:-900";
}

public class KernelOomParserTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);

    private static List<KernelOomKill> Feed(params string[] lines)
    {
        var j = new KernelOomJoiner();
        var kills = new List<KernelOomKill>();
        foreach (var l in lines) kills.AddRange(j.Add(l, Now));
        kills.AddRange(j.Flush(Now, all: true));
        return kills;
    }

    [Fact]
    public void The_measured_memcg_lines_join_into_one_kill()
    {
        var k = Assert.Single(Feed(KernelLines.Invoked, KernelLines.MemcgOomKill, KernelLines.MemcgKilled));
        Assert.Equal("2026-12-13T06:59:11+00:00", k.At);
        Assert.Equal((23508, "python", "memcg", 0), (k.Pid, k.Name, k.Constraint, k.Uid));
        Assert.Equal(KernelLines.Scope, k.Memcg);
        Assert.Equal(KernelLines.Scope, k.TaskMemcg);
        Assert.Equal(203, k.RssMib); // (203776 + 4216 + 0) kB
        Assert.Equal(0, k.OomScoreAdj);
    }

    [Fact]
    public void A_global_pair_gives_a_global_kill_with_the_user_slice_cgroup()
    {
        var k = Assert.Single(Feed(KernelLines.GlobalOomKill, KernelLines.GlobalKilled));
        Assert.Equal(("global", null, "/user.slice/user-1002.slice/session-3.scope"), (k.Constraint, k.Memcg, k.TaskMemcg));
        Assert.Equal((123, "foo", 1002, 1025L, -900), (k.Pid, k.Name, k.Uid, k.RssMib, k.OomScoreAdj));
    }

    [Fact]
    public void The_two_lines_in_either_order_give_the_same_kill()
    {
        var a = Feed(KernelLines.MemcgOomKill, KernelLines.MemcgKilled);
        var b = Feed(KernelLines.MemcgKilled, KernelLines.MemcgOomKill);
        Assert.Equal(a, b);
        Assert.Single(b);
    }

    [Fact]
    public void A_kernel_that_prints_only_one_line_still_gives_a_kill_after_the_flush()
    {
        var only = Assert.Single(Feed(KernelLines.MemcgOomKill));
        Assert.Equal(("python", "memcg", 0, null), (only.Name, only.Constraint, only.Uid, only.RssMib));

        var killed = Assert.Single(Feed(KernelLines.MemcgKilled));
        Assert.Equal(("python", "memcg", 203L, 0), (killed.Name, killed.Constraint, killed.RssMib, killed.Uid));
        Assert.Null(killed.Memcg);
        Assert.Equal("global", Assert.Single(Feed(KernelLines.GlobalKilled)).Constraint);
    }

    [Fact]
    public void A_lone_part_waits_for_its_partner_until_the_flush_age()
    {
        var j = new KernelOomJoiner();
        Assert.Empty(j.Add(KernelLines.MemcgOomKill, Now));
        Assert.Empty(j.Flush(Now.AddSeconds(1)));
        Assert.Single(j.Flush(Now + KernelOomJoiner.MaxWait));
        Assert.Equal(0, j.PendingCount);
    }

    [Fact]
    public void Different_pids_are_not_mixed()
    {
        var kills = Feed(KernelLines.MemcgOomKill, KernelLines.GlobalKilled, KernelLines.GlobalOomKill, KernelLines.MemcgKilled);
        Assert.Equal([123, 23508], kills.Select(k => k.Pid).Order());
        Assert.All(kills, k => Assert.NotNull(k.RssMib));
        Assert.Equal("memcg", kills.Single(k => k.Pid == 23508).Constraint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: Out of memory: no victim")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: oom-kill:constraint=CONSTRAINT_MEMCG,pid=abc")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: oom-kill:")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: Killed process (x) total-vm:1kB")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: Memory cgroup out of memory: Killed process x (y)")]
    [InlineData("2026-12-13T06:59:11+00:00 vm kernel: oom_reaper: reaped process 23508 (python), now anon-rss:0kB, file-rss:0kB, shmem-rss:0kB")]
    [InlineData("-- No entries --")]
    public void Garbage_and_unrelated_lines_give_nothing(string line) => Assert.Empty(Feed(line));

    [Fact]
    public void Missing_fields_and_odd_names_are_tolerated()
    {
        var k = Assert.Single(Feed("2026-12-13T07:00:00+0000 vm kernel: Out of memory: Killed process 77 (tmux: server (x)) total-vm:1kB"));
        Assert.Equal(("tmux: server (x)", 77, null, null), (k.Name, k.Pid, k.RssMib, k.Uid));
        var bare = Assert.Single(Feed("Out of memory: Killed process 5 (a)"));
        Assert.Null(bare.At);
    }

    // A process sets its own name (up to 15 bytes), so it must not be able to change the other fields.
    [Theory]
    [InlineData("a,b")]
    [InlineData("a,oom_memcg=/x")]
    [InlineData("a,task_memcg=/")]
    [InlineData("a,pid=1")]
    [InlineData("a,pid=1,uid=5")]
    [InlineData("a,task=b")]
    [InlineData(",")]
    [InlineData("UID:5")]
    [InlineData("anon-rss:9kB")]
    [InlineData("a) total-vm:1")]
    [InlineData("a (b)")]
    public void A_process_name_cannot_change_the_other_fields(string name)
    {
        var oomLine = KernelLines.MemcgOomKill.Replace(",task=python,", $",task={name},");
        var killedLine = KernelLines.MemcgKilled.Replace("(python)", $"({name})");
        var expected = Assert.Single(Feed(KernelLines.MemcgOomKill, KernelLines.MemcgKilled)) with { Name = name };
        Assert.Equal(expected, Assert.Single(Feed(oomLine, killedLine)));
        Assert.Equal(expected with { RssMib = null, OomScoreAdj = null }, Assert.Single(Feed(oomLine)));
        Assert.Equal(expected with { Memcg = null, TaskMemcg = null }, Assert.Single(Feed(killedLine)));
    }

    [Fact]
    public void An_oom_kill_line_with_missing_fields_is_still_accepted()
    {
        var noTask = Assert.Single(Feed("vm kernel: oom-kill:constraint=CONSTRAINT_NONE,pid=7,uid=3"));
        Assert.Equal(("", 7, 3, "global"), (noTask.Name, noTask.Pid, noTask.Uid, noTask.Constraint));
        var noUid = Assert.Single(Feed("vm kernel: oom-kill:constraint=CONSTRAINT_NONE,task=a,b,pid=7"));
        Assert.Equal(("a,b", 7, null), (noUid.Name, noUid.Pid, noUid.Uid));
        Assert.Empty(Feed("vm kernel: oom-kill:constraint=CONSTRAINT_NONE,task=a"));
    }

    [Fact]
    public void A_repeated_kind_for_one_pid_flushes_the_older_one()
    {
        var kills = Feed(KernelLines.MemcgKilled, KernelLines.MemcgKilled);
        Assert.Equal(2, kills.Count);
    }
}

public class KernelOomFollowerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private sealed class FakeProcess : IJournalProcess
    {
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        public bool Killed { get; private set; }
        public bool NoAccess { get; private set; }
        public event Action? NoAccessDetected;

        public void RaiseNoAccess()
        {
            NoAccess = true;
            NoAccessDetected?.Invoke();
        }

        public void Emit(string line) => _lines.Writer.TryWrite(line);

        public void Exit() => _lines.Writer.TryComplete();

        private int _reads;

        /// <summary>How many times the loop asked for a line: n means it finished handling the first n-1 lines (no sleeps needed).</summary>
        public int Reads => Volatile.Read(ref _reads);

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _reads);
            return await _lines.Reader.WaitToReadAsync(ct).ConfigureAwait(false) && _lines.Reader.TryRead(out var l) ? l : null;
        }

        public void Kill()
        {
            Killed = true;
            Exit();
        }

        public void Dispose()
        {
        }
    }

    private sealed class Rig
    {
        private readonly Queue<FakeProcess?> _procs = new();
        private readonly Lock _lock = new();
        public List<TimeSpan> Delays { get; } = [];
        public int Starts { get; private set; }
        public ManualTimeProvider Time { get; } = new(T0);
        public KernelOomFollower Follower { get; }
        public List<KernelOomKill> Seen { get; } = [];

        public Rig()
        {
            Follower = new KernelOomFollower(Start, Time, Delay, onKill: k => { lock (Seen) Seen.Add(k); });
        }

        public FakeProcess Enqueue()
        {
            var p = new FakeProcess();
            lock (_lock) _procs.Enqueue(p);
            return p;
        }

        private FakeProcess? Start()
        {
            lock (_lock)
            {
                Starts++;
                return _procs.Count > 0 ? _procs.Dequeue() : null;
            }
        }

        private Task Delay(TimeSpan d, CancellationToken ct)
        {
            lock (_lock) Delays.Add(d);
            return Task.Delay(Timeout.Infinite, ct);
        }
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "condition not reached in time");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    // The VM kill, shifted to "now" (the fresh window is 30 s) and an old copy for the replayed backlog.
    private static string Fresh(string line) => System.Text.RegularExpressions.Regex.Replace(line, @"^\S+", "2026-12-13T06:59:50+0000");

    [Fact]
    public async Task Kills_are_buffered_in_order_and_only_fresh_ones_call_onKill()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit("2026-12-13T05:00:00+0000 vm kernel: eth0: link up"); // unrelated
        proc.Emit(KernelLines.MemcgOomKill.Replace("2026-12-13T06:59:11+00:00", "2026-12-13T05:00:01+0000"));
        proc.Emit(KernelLines.MemcgKilled.Replace("2026-12-13T06:59:11+00:00", "2026-12-13T05:00:01+0000")); // old: replayed backlog
        proc.Emit(Fresh(KernelLines.GlobalOomKill));
        proc.Emit(Fresh(KernelLines.GlobalKilled));
        await UntilAsync(() => rig.Follower.TryGetKills(out var k) && k.Count == 2);

        Assert.True(rig.Follower.TryGetKills(out var kills));
        Assert.Equal([23508, 123], kills.Select(k => k.Pid));
        await UntilAsync(() => { lock (rig.Seen) return rig.Seen.Count == 1; });
        lock (rig.Seen) Assert.Equal(123, rig.Seen[0].Pid);
        Assert.Equal("2026-12-13T06:59:50+0000", rig.Follower.LastKillAt); // a kernel kill is what last_kill_at reports
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_kill_without_its_partner_line_is_emitted_by_the_flush()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        proc.Emit(Fresh(KernelLines.MemcgKilled));
        await UntilAsync(() => proc.Reads >= 2); // the loop has handled the line and is holding it for its partner
        Assert.True(rig.Follower.TryGetKills(out var early));
        Assert.Empty(early);
        rig.Time.Advance(KernelOomJoiner.MaxWait);
        rig.Follower.FlushPending();

        Assert.True(rig.Follower.TryGetKills(out var kills));
        Assert.Equal(23508, Assert.Single(kills).Pid);
        lock (rig.Seen) Assert.Single(rig.Seen);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_new_child_replays_and_replaces_the_buffer_and_the_restart_backs_off()
    {
        var rig = new Rig();
        var first = rig.Enqueue();
        var second = rig.Enqueue();
        rig.Follower.Start();
        first.Emit(Fresh(KernelLines.GlobalOomKill));
        first.Emit(Fresh(KernelLines.GlobalKilled));
        await UntilAsync(() => rig.Follower.TryGetKills(out var k) && k.Count == 1);

        first.Exit();
        await UntilAsync(() => rig.Delays.Count == 1);
        Assert.Equal(TimeSpan.FromSeconds(2), rig.Delays[0]);
        Assert.False(rig.Follower.TryGetKills(out _));
        Assert.Null(rig.Follower.LastKillAt);
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task No_access_is_not_following_and_the_child_is_killed()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        await UntilAsync(() => proc.Reads >= 1);
        proc.RaiseNoAccess();
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        await UntilAsync(() => rig.Delays.Count == 1);
        Assert.True(proc.Killed);
        Assert.False(rig.Follower.TryGetKills(out _));
        rig.Follower.Dispose();
    }

    [Fact]
    public async Task A_silent_child_counts_as_following_after_the_grace_and_stop_kills_it()
    {
        var rig = new Rig();
        var proc = rig.Enqueue();
        rig.Follower.Start();
        await UntilAsync(() => proc.Reads >= 1);
        Assert.False(rig.Follower.TryGetKills(out _));
        rig.Time.Advance(JournalChildLoop.StartupGrace);
        Assert.True(rig.Follower.TryGetKills(out var none));
        Assert.Empty(none);

        await rig.Follower.StopAsync(Wait).WaitAsync(Wait, TestContext.Current.CancellationToken);
        Assert.True(proc.Killed);
        Assert.Equal(1, rig.Starts);
    }

    [Fact]
    public async Task A_failing_start_never_throws_out_and_is_logged()
    {
        var logged = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var f = new KernelOomFollower(() => throw new InvalidOperationException("no journalctl"), new ManualTimeProvider(T0),
            (_, ct) => Task.Delay(Timeout.Infinite, ct), (reason, _) => logged.TrySetResult(reason));
        f.Start();
        Assert.Equal("journalctl failed: no journalctl", await logged.Task.WaitAsync(Wait, TestContext.Current.CancellationToken));
        await f.StopAsync(Wait);
    }

    [Fact]
    public void NewestKill_picks_the_later_timestamp()
    {
        Assert.Equal("2026-12-13T07:00:00+0000", ServerHost.NewestKill("2026-12-13T06:00:00+0000", "2026-12-13T07:00:00+0000"));
        Assert.Equal("2026-12-13T07:00:00+00:00", ServerHost.NewestKill("2026-12-13T07:00:00+00:00", "2026-12-13T06:59:00+0000"));
        Assert.Equal("x", ServerHost.NewestKill("x", null));
        Assert.Null(ServerHost.NewestKill(null, null));
    }
}

public sealed class KernelOomReaderTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-kernel-" + Guid.NewGuid().ToString("N"));

    public KernelOomReaderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private sealed class Runner(CommandResult result) : CommandRunner
    {
        public int Calls;
        public string[] LastArgs = [];

        public override CommandResult Run(string file, string[] args, TimeSpan timeout)
        {
            Calls++;
            LastArgs = args;
            return result;
        }
    }

    private static string Journal => string.Join('\n', KernelLines.MemcgOomKill, KernelLines.MemcgKilled, "x: other");

    [Fact]
    public void One_shot_read_parses_kills_asks_for_the_kernel_and_is_cached_single_flight()
    {
        var time = new ManualTimeProvider(T0);
        var runner = new Runner(new CommandResult(true, Journal));
        var reader = new KernelOomReader(runner, null, time);
        var r = reader.Read();
        Assert.Equal("read", r.Source);
        Assert.Equal(23508, Assert.Single(r.Kills).Pid);
        Assert.Equal(["-k", "-n", "200", "--no-pager", "-o", "short-iso"], runner.LastArgs);
        reader.Read();
        Assert.Equal(1, runner.Calls);
        time.Advance(EarlyOomReader.JournalCacheTtl);
        reader.Read();
        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public void Unreadable_denied_and_absent_are_told_apart()
    {
        Assert.Equal("unreadable", new KernelOomReader(new Runner(new CommandResult(false, "error: timeout", NotRun: true)), null, new ManualTimeProvider(T0)).Read().Source);
        Assert.Equal("unreadable", new KernelOomReader(new Runner(new CommandResult(true, "-- No entries --",
            Stderr: "Hint: You are currently not seeing messages from other users and the system.")), null, new ManualTimeProvider(T0)).Read().Source);
        Assert.Equal("absent", new KernelOomReader(new Runner(new CommandResult(false,
            "error: An error occurred trying to start process 'journalctl' ... No such file or directory", NotRun: true)), null, new ManualTimeProvider(T0)).Read().Source);
    }

    [Fact]
    public void A_machine_without_a_journal_is_absent_for_both_journals_and_runs_nothing()
    {
        var fs = new ProcFs(_root);
        var runner = new Runner(new CommandResult(true, Journal));
        Assert.Equal(new KernelRead([], "absent"), new KernelOomReader(runner, fs, new ManualTimeProvider(T0)).Read());
        Assert.Equal(new JournalRead("", "absent"), new EarlyOomReader(runner, fs, new ManualTimeProvider(T0)).ReadJournal());
        Assert.Equal(0, runner.Calls);

        Directory.CreateDirectory(Path.Combine(_root, "run/log/journal"));
        Assert.Equal("read", new KernelOomReader(runner, fs, new ManualTimeProvider(T0)).Read().Source);
        Assert.Equal("read", new EarlyOomReader(runner, fs, new ManualTimeProvider(T0)).ReadJournal().Source);
    }
}

public sealed class KernelKillDescriberTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-kdesc-" + Guid.NewGuid().ToString("N"));
    private readonly MetricsReader _reader;

    public KernelKillDescriberTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "etc"));
        File.WriteAllText(Path.Combine(_root, "etc/passwd"), "root:x:0:0::/root:/bin/sh\nclu:x:1002:1002::/home/clu:/bin/sh\n");
        _reader = new MetricsReader(new ProcFs(_root));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static KernelOomKill Memcg() => new("2026-12-13T06:59:11+00:00", 23508, "python", "memcg", KernelLines.Scope, KernelLines.Scope, 0, 203, 0);

    private string ScopeDir => Path.Combine(_root, "sys/fs/cgroup" + KernelLines.Scope);

    [Fact]
    public void A_memcg_kill_is_identified_from_the_kernel_lines_alone_and_reads_the_live_limit()
    {
        Directory.CreateDirectory(ScopeDir);
        File.WriteAllText(Path.Combine(ScopeDir, "memory.max"), "209715200\n");
        var k = new KernelKillDescriber(_reader, new CgroupLimitCache()).Describe(Memcg());

        Assert.Equal(("kernel", "SIGKILL", "memcg", 200L, KernelLines.Scope), (k.Killer, k.Signal, k.Constraint, k.MemoryMaxMib, k.Memcg));
        var id = k.Identity!;
        Assert.Equal((0, "root", KernelLines.Scope, "6782d927aa7e", "kernel"), (id.Uid, id.User, id.Cgroup, id.ContainerId, id.IdentifiedBy));
        Assert.Equal("docker-" + KernelLines.ScopeId + ".scope", id.Unit);
        Assert.Null(id.Ppid); // nothing is read from /proc
        Assert.Equal(203, k.RssMib);
    }

    [Fact]
    public void The_limit_comes_from_the_cache_after_the_cgroup_is_gone_and_is_kept()
    {
        var cache = new CgroupLimitCache();
        cache.Observe(T0, [new ContainerUsage("6782d927aa7e", "container", "docker", KernelLines.Scope, 5 << 20, 200L << 20, 200L << 20, null, null, null, null, null, null, null, null, null, null, null)]);
        var d = new KernelKillDescriber(_reader, cache);
        Assert.False(Directory.Exists(ScopeDir)); // --rm: already removed
        Assert.Equal(200, d.Describe(Memcg()).MemoryMaxMib);
        Assert.Equal(200L << 20, cache.Get(KernelLines.Scope)!.Value.PeakBytes);
    }

    [Fact]
    public void An_unknown_limit_is_null_and_a_late_cache_entry_is_picked_up_later()
    {
        var cache = new CgroupLimitCache();
        var d = new KernelKillDescriber(_reader, cache);
        Assert.Null(d.Describe(Memcg()).MemoryMaxMib);
        cache.Observe(T0, [new ContainerUsage("6782d927aa7e", "container", "docker", KernelLines.Scope, null, null, 100L << 20, null, null, null, null, null, null, null, null, null, null, null)]);
        Assert.Equal(100, d.Describe(Memcg()).MemoryMaxMib);
    }

    [Fact]
    public void A_global_user_slice_kill_has_no_limit_and_a_user_name_and_never_a_container()
    {
        var kill = new KernelOomKill("2026-12-13T07:10:00+0000", 123, "foo", "global", null, "/user.slice/user-1002.slice/session-3.scope", 1002, 1025, -900);
        var k = new KernelKillDescriber(_reader).Describe(kill);
        Assert.Equal(("global", null, "clu", "session-3.scope", null, -900), (k.Constraint, k.MemoryMaxMib, k.Identity!.User, k.Identity.Unit, k.Identity.ContainerId, k.OomScoreAdj));
    }

    [Fact]
    public void A_path_with_dot_dot_is_never_read_and_the_cache_is_bounded()
    {
        File.WriteAllText(Path.Combine(_root, "memory.max"), "1048576\n");
        Assert.Null(_reader.CgroupMemoryMax("/../.."));
        Assert.Null(_reader.CgroupMemoryMax("relative"));
        var cache = new CgroupLimitCache();
        var rows = Enumerable.Range(0, CgroupLimitCache.Capacity + 50)
            .Select(i => new ContainerUsage("c" + i, "container", "docker", "/g" + i, null, null, 1L, null, null, null, null, null, null, null, null, null, null, null)).ToList();
        cache.Observe(T0, rows);
        Assert.Equal(CgroupLimitCache.Capacity, cache.Count);
    }
}

public sealed class KernelKillPayloadTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);

    private static EarlyOomKill Kernel(string at, int pid = 23508) => new(at, "SIGKILL", pid, "python", 203, 0,
        new KillIdentity(0, "root", null, null, KernelLines.Scope, "docker-x.scope", "6782d927aa7e", "kernel"),
        "kernel", "memcg", KernelLines.Scope, 200, 0);

    private static JsonElement Write(string journal, IReadOnlyList<EarlyOomKill> kernel, string kernelSource = "following")
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
            EarlyOomPayload.Write(w, "active", 3, journal, "following", null, kernel, kernelSource);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    [Fact]
    public void Kernel_and_earlyoom_kills_are_merged_by_time_with_the_killer_field()
    {
        var journal = "2026-12-13T06:50:00+0000 vm earlyoom[1]: sending SIGTERM to process 11 uid 0 \"bash\": badness 1, VmRSS 5 MiB\n"
            + "2026-12-13T07:05:00+0000 vm earlyoom[1]: sending SIGKILL to process 12 uid 0 \"sh\": badness 1, VmRSS 6 MiB";
        var p = Write(journal, [Kernel("2026-12-13T06:59:11+00:00")]);
        var kills = p.GetProperty("kills").EnumerateArray().ToArray();

        Assert.Equal(["earlyoom", "kernel", "earlyoom"], kills.Select(k => k.GetProperty("killer").GetString()));
        Assert.Equal([11, 23508, 12], kills.Select(k => k.GetProperty("pid").GetInt32()));
        Assert.Equal(3, p.GetProperty("kills_in_log").GetInt32());
        Assert.Equal("following", p.GetProperty("kernel_journal").GetString());

        var kernel = kills[1];
        Assert.Equal(("memcg", KernelLines.Scope, 200, "kernel", "6782d927aa7e", "root", 0),
            (kernel.GetProperty("constraint").GetString(), kernel.GetProperty("memcg").GetString(), kernel.GetProperty("memory_max_mib").GetInt32(),
                kernel.GetProperty("identified_by").GetString(), kernel.GetProperty("container_id").GetString(), kernel.GetProperty("user").GetString(),
                kernel.GetProperty("oom_score_adj").GetInt32()));
        Assert.Equal("SIGKILL", kernel.GetProperty("signal").GetString());
        Assert.Equal(JsonValueKind.Null, kills[0].GetProperty("constraint").ValueKind);
        Assert.Equal(JsonValueKind.Null, kills[0].GetProperty("memory_max_mib").ValueKind);
    }

    [Fact]
    public void The_same_cap_of_20_applies_to_the_merged_list_and_a_kernel_only_log_works()
    {
        var kernel = Enumerable.Range(0, 25).Select(i => Kernel($"2026-12-13T06:{i:00}:00+0000", 1000 + i)).ToList();
        var p = Write("", kernel, "read");
        Assert.Equal(25, p.GetProperty("kills_in_log").GetInt32());
        var kills = p.GetProperty("kills");
        Assert.Equal(20, kills.GetArrayLength());
        Assert.Equal(1005, kills[0].GetProperty("pid").GetInt32());
        Assert.Equal("read", p.GetProperty("kernel_journal").GetString());
    }

    [Fact]
    public void Every_kill_field_is_in_the_schema_and_the_required_ones_are_always_written()
    {
        var p = Write("2026-12-13T06:50:00+0000 vm earlyoom[1]: sending SIGTERM to process 11 uid 0 \"bash\": badness 1, VmRSS 5 MiB", [Kernel("2026-12-13T06:59:11+00:00")]);
        using var schema = JsonDocument.Parse(Schemas.EarlyOomOutput);
        var top = schema.RootElement;
        Assert.All(top.GetProperty("required").EnumerateArray(), r => Assert.True(p.TryGetProperty(r.GetString()!, out _), r.GetString()));
        var item = top.GetProperty("properties").GetProperty("kills").GetProperty("items");
        var props = item.GetProperty("properties");
        foreach (var kill in p.GetProperty("kills").EnumerateArray())
        {
            Assert.All(kill.EnumerateObject(), f => Assert.True(props.TryGetProperty(f.Name, out _), f.Name));
            Assert.All(item.GetProperty("required").EnumerateArray(), r => Assert.True(kill.TryGetProperty(r.GetString()!, out _), r.GetString()));
        }

        Assert.Contains("absent", top.GetProperty("properties").GetProperty("journal").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.True(top.GetProperty("properties").TryGetProperty("kernel_journal", out _));
    }

    [Fact]
    public void Peaks_container_rows_carry_oom_kills_in_payload_and_schema()
    {
        var peaks = new ContainerPeaks();
        peaks.Record(T0, "6782d927aa7e", "container", "docker", 5 << 20, 1);
        peaks.RecordOomKill(T0.AddSeconds(1), "6782d927aa7e", "container", "docker", 200L << 20);
        peaks.RecordOomKill(T0.AddSeconds(30), "6782d927aa7e", "container", "docker", null);
        var row = Assert.Single(peaks.Summarize(TimeSpan.FromMinutes(5), T0.AddMinutes(1), 10));
        Assert.Equal((2, 200L << 20), (row.OomKills, row.MemoryPeakBytes));

        var ring = new PeakRing(10);
        ring.Containers.RecordOomKill(T0, "aaaaaaaaaaaa", "container", "docker", 1 << 20);
        using var d = JsonDocument.Parse(JsonOut.Write(w => PeaksPayload.Write(w, ring.Summarize(TimeSpan.FromMinutes(5), T0))));
        Assert.Equal(1, d.RootElement.GetProperty("containers")[0].GetProperty("oom_kills").GetInt32());
        using var schema = JsonDocument.Parse(Schemas.PeaksOutput);
        var item = schema.RootElement.GetProperty("properties").GetProperty("containers").GetProperty("items");
        Assert.True(item.GetProperty("properties").TryGetProperty("oom_kills", out _));
    }
}

public sealed class KernelKillEventTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-kevt-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(T0);

    public KernelKillEventTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static EarlyOomKill Kill() => new("2026-12-13T06:59:11+00:00", "SIGKILL", 23508, "python", 203, 0,
        new KillIdentity(0, "root", null, null, KernelLines.Scope, "docker-x.scope", "6782d927aa7e", "kernel"),
        "kernel", "memcg", KernelLines.Scope, 200, 0);

    [Fact]
    public void A_kernel_kill_is_recorded_once_with_killer_constraint_and_limit_and_deduped_across_a_restart()
    {
        var dir = Path.Combine(_root, "state");
        var store = new EventStore(dir, _time);
        var reader = new MetricsReader(new ProcFs(_root));
        var recorder = new EventRecorder(store, reader, () => null, null, null, _time);
        recorder.OnKill(Kill());
        recorder.OnKill(Kill()); // the same kill again (replayed by the follower)

        var e = Assert.Single(store.Query(TimeSpan.FromHours(1), "kill", 10));
        var k = e.Kill!;
        Assert.Equal(("kernel", "memcg", KernelLines.Scope, 200L, 0), (k.Killer, k.Constraint, k.Memcg, k.MemoryMaxMib, k.OomScoreAdj));
        Assert.Equal(("kernel", "6782d927aa7e", 0, "root"), (k.IdentifiedBy, k.ContainerId, k.Uid, k.User));

        // restart: the new store loads the file, the replayed kill is not recorded again, and the fields survive the round trip
        var again = new EventStore(dir, _time);
        new EventRecorder(again, reader, () => null, null, null, _time).OnKill(Kill());
        var loaded = Assert.Single(again.Query(TimeSpan.FromHours(1), "kill", 10)).Kill!;
        Assert.Equal(("kernel", "memcg", 200L), (loaded.Killer, loaded.Constraint, loaded.MemoryMaxMib));

        using var doc = JsonDocument.Parse(JsonOut.Write(w => EventsPayload.Write(w, true, 172800, again.Query(TimeSpan.FromHours(1), null, 10), 0)));
        Assert.Equal("kernel", doc.RootElement.GetProperty("events")[0].GetProperty("kill").GetProperty("killer").GetString());
    }
}

public class KernelHookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private static readonly HookSettings S = HookSettings.Load(_ => null);
    private static readonly HookInput Ls = new("PostToolUse", "Bash", "ls");

    private static List<EarlyOomKill> Parse(string kills)
    {
        using var doc = JsonDocument.Parse("{\"kills\":[" + kills + "]}");
        return HookClient.ParseKills(doc.RootElement);
    }

    private const string MemcgJson = """{"at":"2026-12-13T06:59:11+00:00","killer":"kernel","signal":"SIGKILL","pid":23508,"name":"python","rss_mib":203,"uid":0,"user":"root","ppid":null,"parent":null,"cgroup":"/system.slice/docker-6782d927aa7ea9b0.scope","unit":null,"container_id":"6782d927aa7e","identified_by":"kernel","constraint":"memcg","memcg":"/system.slice/x.scope","memory_max_mib":200,"oom_score_adj":0}""";
    private const string GlobalJson = """{"at":"2026-12-13T06:59:30+00:00","killer":"kernel","signal":"SIGKILL","pid":123,"name":"foo","rss_mib":1025,"uid":1002,"user":"clu","ppid":null,"parent":null,"cgroup":"/user.slice/user-1002.slice/session-3.scope","unit":"session-3.scope","container_id":null,"identified_by":"kernel","constraint":"global","memcg":null,"memory_max_mib":null,"oom_score_adj":-900}""";

    private static string Explain(EarlyOomKill k, DateTimeOffset? now = null) =>
        HookDecider.Decide(HookClientKind.Claude, HookEvent.PostToolUse, Ls, new HookHealth("ok", [], k.At), [k], HookState.Empty, now ?? T0, S).Output!.Text;

    [Fact]
    public void Parse_reads_the_kernel_fields_and_old_servers_mean_earlyoom()
    {
        var m = Parse(MemcgJson).Single();
        Assert.Equal(("kernel", "memcg", 200L, "/system.slice/x.scope", 0, "kernel"), (m.Killer, m.Constraint, m.MemoryMaxMib, m.Memcg, m.OomScoreAdj, m.Identity!.IdentifiedBy));
        var g = Parse(GlobalJson).Single();
        Assert.Equal(("global", null, -900), (g.Constraint, g.MemoryMaxMib, g.OomScoreAdj));

        var old = Parse("""{"at":"2026-12-12T21:08:48+00:00","signal":"SIGTERM","pid":1,"name":"x"}""").Single();
        Assert.Equal(("earlyoom", null, null), (old.Killer, old.Constraint, old.MemoryMaxMib));
        var nulls = Parse("""{"at":null,"killer":null,"signal":"SIGKILL","pid":1,"name":"x","constraint":null,"memory_max_mib":null}""").Single();
        Assert.Equal("earlyoom", nulls.Killer);
    }

    [Fact]
    public void A_memcg_kill_says_the_container_hit_its_limit()
    {
        var text = Explain(Parse(MemcgJson).Single(), T0.AddSeconds(-410).AddSeconds(420 - 9));
        Assert.Equal("the kernel killed \"python\" (pid 23508, 203 MiB, uid 0 root, container 6782d927aa7e) because its container hit its memory limit (200 MiB); this is not a bug in the code: raise the container's --memory or reduce what runs in it.", text);
    }

    [Fact]
    public void A_memcg_kill_without_a_limit_or_a_container_degrades_cleanly()
    {
        var noLimit = Parse(MemcgJson.Replace("\"memory_max_mib\":200", "\"memory_max_mib\":null")).Single();
        Assert.Contains("because its container hit its memory limit;", Explain(noLimit));
        var cgroup = Parse(MemcgJson.Replace("\"container_id\":\"6782d927aa7e\"", "\"container_id\":null")).Single();
        Assert.Contains("because its cgroup hit its memory limit (200 MiB); this is not a bug in the code: raise the limit (MemoryMax)", Explain(cgroup));
    }

    [Fact]
    public void A_global_kernel_kill_says_the_machine_ran_out_of_memory()
    {
        var text = Explain(Parse(GlobalJson).Single());
        Assert.Equal("the kernel OOM killer killed \"foo\" (pid 123, 1025 MiB, uid 1002 clu, unit \"session-3.scope\") at 2026-12-13T06:59:30+00:00 because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.", text);
        var unknown = Parse(GlobalJson.Replace("\"constraint\":\"global\"", "\"constraint\":null")).Single();
        Assert.Contains("because the machine ran out of memory", Explain(unknown));
    }

    [Fact]
    public void Health_last_kill_at_from_a_kernel_kill_makes_the_post_hook_ask_and_an_old_one_does_not()
    {
        var health = new HookHealth("ok", [], "2026-12-13T06:59:50+0000");
        Assert.True(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, health, HookState.Empty, T0));
        Assert.False(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, health, HookState.Empty, T0.AddMinutes(10)));
        Assert.False(HookDecider.NeedsEarlyOom(HookEvent.PostToolUse, health, HookState.Empty with { LastKillAt = T0 }, T0));

        // and the explainer is delivered once, then not again
        var kill = Parse(MemcgJson.Replace("2026-12-13T06:59:11+00:00", "2026-12-13T06:59:50+00:00")).Single();
        var first = HookDecider.Decide(HookClientKind.Claude, HookEvent.PostToolUse, Ls, health, [kill], HookState.Empty, T0, S);
        Assert.NotNull(first.Output);
        var second = HookDecider.Decide(HookClientKind.Claude, HookEvent.PostToolUse, Ls, health, [kill], first.State, T0.AddSeconds(5), S);
        Assert.Null(second.Output);
    }
}

public sealed class ContainerMemoryPeakTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 7, 0, 0, TimeSpan.Zero);
    private const long Mib = 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sysmon-mpeak-" + Guid.NewGuid().ToString("N"));
    private readonly string _dir;
    private readonly ContainerPeaks _peaks = new();
    private readonly CgroupLimitCache _limits = new();
    private readonly ContainerWatcher _watcher;

    public ContainerMemoryPeakTests()
    {
        _dir = Path.Combine(_root, "sys/fs/cgroup/system.slice", "docker-" + KernelLines.ScopeId + ".scope");
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_root, "sys/fs/cgroup/cgroup.controllers"), "cpu memory io\n");
        _watcher = new ContainerWatcher(new MetricsReader(new ProcFs(_root)), TimeSpan.FromSeconds(1), _peaks, _limits);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Set(long current, long? peak, long? max = null)
    {
        File.WriteAllText(Path.Combine(_dir, "memory.current"), current + "\n");
        var f = Path.Combine(_dir, "memory.peak");
        if (peak is { } p) File.WriteAllText(f, p + "\n");
        else File.Delete(f);
        if (max is { } m) File.WriteAllText(Path.Combine(_dir, "memory.max"), m + "\n");
    }

    private long PeakAt(int second) =>
        Assert.Single(_peaks.Summarize(TimeSpan.FromMinutes(1), T0.AddSeconds(second), 10)).MemoryPeakBytes;

    [Fact]
    public void A_container_that_appears_later_shows_its_own_memory_peak_not_the_sampled_5_mib()
    {
        _watcher.Observe(T0); // the watcher's first observation, nothing in the cgroup yet
        Set(5 * Mib + 600_000, 200 * Mib, 200 * Mib); // the allocation happened between two ticks; the sample sees 5.6 MiB
        _watcher.Observe(T0.AddSeconds(1));
        Assert.Equal(200 * Mib, PeakAt(2));
        Assert.Equal(200L * Mib, _limits.Get("/system.slice/docker-" + KernelLines.ScopeId + ".scope")!.Value.MaxBytes);
    }

    [Fact]
    public void An_old_peak_from_before_the_watcher_started_is_not_pulled_into_the_window_and_a_growth_is()
    {
        Set(10 * Mib, 900 * Mib);
        _watcher.Observe(T0); // first observation: memory.peak may predate the window
        Assert.Equal(10 * Mib, PeakAt(1));
        Set(12 * Mib, 900 * Mib);
        _watcher.Observe(T0.AddSeconds(1));
        Assert.Equal(12 * Mib, PeakAt(2));
        Set(12 * Mib, 950 * Mib); // grew since the last observation: that peak happened now
        _watcher.Observe(T0.AddSeconds(2));
        Assert.Equal(950 * Mib, PeakAt(3));
    }

    [Fact]
    public void Without_memory_peak_the_sampled_maximum_is_used_and_the_value_outlives_the_container()
    {
        _watcher.Observe(T0);
        Set(30 * Mib, null);
        _watcher.Observe(T0.AddSeconds(1));
        Set(70 * Mib, null);
        _watcher.Observe(T0.AddSeconds(2));
        Set(20 * Mib, null);
        _watcher.Observe(T0.AddSeconds(3));
        Directory.Delete(_dir, recursive: true); // the container is gone
        _watcher.Observe(T0.AddSeconds(4));
        Assert.Equal(70 * Mib, PeakAt(5));
    }
}
