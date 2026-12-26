using SysMon.Metrics;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

public class CommandRunnerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void True_is_ok_false_and_missing_binary_are_not()
    {
        var runner = new CommandRunner();
        Assert.True(runner.Run("true", [], Timeout).Ok);
        Assert.False(runner.Run("false", [], Timeout).Ok);
        Assert.False(runner.Run("/nonexistent/sysmon-test-binary", [], Timeout).Ok); // must not throw
    }

    [Fact]
    public void Programs_are_found_in_system_directories_only()
    {
        Assert.Contains(SystemCommand.Resolve("sh"), new[] { "/usr/bin/sh", "/bin/sh", "/run/current-system/sw/bin/sh" });
        Assert.Equal("/opt/x", SystemCommand.Resolve("/opt/x"));
        Assert.Throws<ArgumentException>(() => SystemCommand.Resolve("./journalctl"));

        // .NET would find this one next to the executable, like one in the current directory.
        var planted = Path.Combine(AppContext.BaseDirectory, "sysmon-test-planted");
        File.WriteAllText(planted, "#!/bin/sh\necho planted\n");
        File.SetUnixFileMode(planted, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var r = new CommandRunner().Run("sysmon-test-planted", [], Timeout);
            Assert.True(r.NotRun);
            Assert.Contains("No such file or directory", r.Output);
        }
        finally
        {
            File.Delete(planted);
        }
    }

    [Fact]
    public void Children_work_in_the_root_directory() =>
        Assert.Equal("/", new CommandRunner().Run("sh", ["-c", "pwd"], Timeout).Output);

    [Fact]
    public void Stderr_is_reported_separately_even_when_stdout_has_text()
    {
        var r = new CommandRunner().Run("sh", ["-c", "echo out; echo err >&2"], Timeout);
        Assert.Equal("out", r.Output);
        Assert.Equal("err", r.Stderr);
    }

    [Fact]
    public void ScrubEnvironment_removes_only_the_service_manager_variables_and_the_token()
    {
        var env = new Dictionary<string, string?> { ["PATH"] = "/usr/bin", ["HOME"] = "/root", ["LANG"] = "C", ["SYSMON_TOKEN"] = "t" };
        foreach (var name in CommandRunner.ServiceManagerVariables) env[name] = "x";
        CommandRunner.ScrubEnvironment(env);
        Assert.Equal(["HOME", "LANG", "PATH"], env.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            ["LISTEN_FDNAMES", "LISTEN_FDS", "LISTEN_PID", "NOTIFY_SOCKET", "WATCHDOG_PID", "WATCHDOG_USEC"],
            CommandRunner.ServiceManagerVariables.Order(StringComparer.Ordinal));
    }

    // The test process gets NOTIFY_SOCKET etc. for the duration of the call and the old values are restored. Nothing else
    // in the suite reads these variables (SystemdNotifier takes the lookup as a parameter), so parallel classes are unaffected.
    [Fact]
    public void Children_do_not_inherit_service_manager_variables_but_keep_the_rest()
    {
        var saved = CommandRunner.ServiceManagerVariables.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var name in CommandRunner.ServiceManagerVariables) Environment.SetEnvironmentVariable(name, "/nonexistent/sysmon-test");
            Environment.SetEnvironmentVariable("SYSMON_TEST_KEEP", "kept");
            var script = string.Join(';', CommandRunner.ServiceManagerVariables.Select(n => $"printf '%s ' \"${{{n}-unset}}\"")) +
                         ";printf '%s' \"$SYSMON_TEST_KEEP\"";
            var r = new CommandRunner().Run("/bin/sh", ["-c", script], Timeout);
            Assert.True(r.Ok, r.Output);
            Assert.Equal("unset unset unset unset unset unset kept", r.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SYSMON_TEST_KEEP", null);
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private sealed class FakeRunner(CommandResult result) : CommandRunner
    {
        public override CommandResult Run(string file, string[] args, TimeSpan timeout) => result;
    }

    [Fact]
    public void EarlyOom_active_passes_output_through_even_on_failure()
    {
        Assert.Equal("inactive", new EarlyOomReader(new FakeRunner(new(false, "inactive"))).Active());
        Assert.Equal("unknown", new EarlyOomReader(new FakeRunner(new(false, ""))).Active());
    }

    [Fact]
    public void EarlyOom_active_is_unknown_when_systemctl_cannot_run()
    {
        Assert.Equal("unknown", new EarlyOomReader(new FakeRunner(new(false, "error: boom", NotRun: true))).Active());
        Assert.Equal("unknown", new EarlyOomReader(new FakeRunner(new(false, "error: timeout", NotRun: true))).Active());
    }

    [Fact]
    public void Missing_and_timed_out_commands_are_marked_not_run()
    {
        var runner = new CommandRunner();
        Assert.True(runner.Run("/nonexistent/sysmon-test-binary", [], Timeout).NotRun);
        Assert.True(runner.Run("sleep", ["5"], TimeSpan.FromMilliseconds(200)).NotRun);
        Assert.False(runner.Run("false", [], Timeout).NotRun);
    }

    [Theory]
    [InlineData("Failed to retrieve unit state: Transport endpoint is not connected")]
    [InlineData("Failed to connect to bus: No such file or directory")]
    [InlineData("active\nsomething else")]
    public void EarlyOom_active_never_returns_error_text(string output)
    {
        Assert.Equal("unknown", new EarlyOomReader(new FakeRunner(new(false, output))).Active());
    }

    [Fact]
    public void EarlyOom_active_falls_back_to_proc_when_systemctl_gives_no_state()
    {
        var root = Directory.CreateTempSubdirectory("sysmon-earlyoom-");
        try
        {
            Directory.CreateDirectory(Path.Combine(root.FullName, "proc", "7"));
            File.WriteAllText(Path.Combine(root.FullName, "proc", "7", "comm"), "bash\n");
            var fs = new ProcFs(root.FullName);
            var busError = new FakeRunner(new(false, "Failed to retrieve unit state: Transport endpoint is not connected"));
            var notRun = new FakeRunner(new(false, "error: ErrorStartingProcess", NotRun: true));

            Assert.Equal("unknown", new EarlyOomReader(busError, fs).Active());

            Directory.CreateDirectory(Path.Combine(root.FullName, "proc", "42"));
            File.WriteAllText(Path.Combine(root.FullName, "proc", "42", "comm"), "earlyoom\n");
            Assert.Equal("active", new EarlyOomReader(busError, fs).Active());
            Assert.Equal("active", new EarlyOomReader(notRun, fs).Active());
            // A real unit state from systemctl wins over /proc.
            Assert.Equal("inactive", new EarlyOomReader(new FakeRunner(new(false, "inactive")), fs).Active());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void EarlyOom_journal_is_empty_on_failure()
    {
        Assert.Equal("", new EarlyOomReader(new FakeRunner(new(false, "error: timeout"))).Journal());
        Assert.Equal("line", new EarlyOomReader(new FakeRunner(new(true, "line"))).Journal());
    }

    private sealed class CountingRunner(Func<int, CommandResult> respond, Action? onRun = null) : CommandRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public override CommandResult Run(string file, string[] args, TimeSpan timeout)
        {
            var n = Interlocked.Increment(ref _calls);
            onRun?.Invoke();
            return respond(n);
        }
    }

    private static readonly DateTimeOffset T0 = new(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EarlyOom_journal_concurrent_callers_share_one_read()
    {
        using var inRun = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var runner = new CountingRunner(_ => new(true, "line"), () => { inRun.Set(); release.Wait(TestContext.Current.CancellationToken); });
        var reader = new EarlyOomReader(runner, time: new ManualTimeProvider(T0));

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(reader.Journal)).ToArray();
        Assert.True(inRun.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await Task.Delay(100, TestContext.Current.CancellationToken); // let the other callers reach the gate
        release.Set();
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Equal(1, runner.Calls);
        Assert.All(results, r => Assert.Equal("line", r));
    }

    [Fact]
    public void EarlyOom_journal_success_is_cached_for_the_ttl_only()
    {
        var time = new ManualTimeProvider(T0);
        var runner = new CountingRunner(n => new(true, "read " + n));
        var reader = new EarlyOomReader(runner, time: time);

        Assert.Equal("read 1", reader.Journal());
        time.Advance(EarlyOomReader.JournalCacheTtl - TimeSpan.FromSeconds(1));
        Assert.Equal("read 1", reader.Journal());
        Assert.Equal(1, runner.Calls);

        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("read 2", reader.Journal());
        Assert.Equal(2, runner.Calls);
    }

    [Fact]
    public void EarlyOom_journal_failure_is_cached_only_briefly()
    {
        var time = new ManualTimeProvider(T0);
        var runner = new CountingRunner(n => n == 1 ? new(false, "error: timeout", NotRun: true) : new(true, "kill line"));
        var reader = new EarlyOomReader(runner, time: time);

        Assert.Equal("", reader.Journal());
        Assert.Equal("", reader.Journal()); // queued callers share the failure
        Assert.Equal(1, runner.Calls);

        time.Advance(EarlyOomReader.JournalFailureTtl + TimeSpan.FromMilliseconds(1));
        Assert.True(EarlyOomReader.JournalFailureTtl < EarlyOomReader.JournalCacheTtl);
        Assert.Equal("kill line", reader.Journal());
        Assert.Equal(2, runner.Calls);
    }
}
