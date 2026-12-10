using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class VmStatParserTests
{
    [Theory]
    [InlineData("vmstat.txt", 0L)]
    [InlineData("vmstat-oom7.txt", 7L)]
    public void Reads_oom_kill(string fixture, long expected) =>
        Assert.Equal(expected, VmStatParser.ParseOomKill(Fixture.Read(fixture)));

    [Fact]
    public void Missing_counter_returns_null() =>
        Assert.Null(VmStatParser.ParseOomKill(Fixture.Read("vmstat-no-oom.txt")));

    [Fact]
    public void Malformed_value_returns_null() => Assert.Null(VmStatParser.ParseOomKill("oom_kill x\n"));
}
