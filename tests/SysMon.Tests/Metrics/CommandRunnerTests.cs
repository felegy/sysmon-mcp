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
    public void EarlyOom_recent_log_is_empty_on_failure()
    {
        Assert.Equal("", new EarlyOomReader(new FakeRunner(new(false, "error: timeout"))).RecentLog());
        Assert.Equal("line", new EarlyOomReader(new FakeRunner(new(true, "line"))).RecentLog());
    }
}
