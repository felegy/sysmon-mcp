using SysMon.Metrics;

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
    public void ScrubEnvironment_removes_only_the_service_manager_variables()
    {
        var env = new Dictionary<string, string?> { ["PATH"] = "/usr/bin", ["HOME"] = "/root", ["LANG"] = "C" };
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
}
