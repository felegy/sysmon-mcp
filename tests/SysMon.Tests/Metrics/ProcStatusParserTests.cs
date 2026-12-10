using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class ProcStatusParserTests
{
    [Fact]
    public void Parses_name_and_rss()
    {
        var s = ProcStatusParser.Parse(Fixture.Read("status-firefox.txt"));
        Assert.NotNull(s);
        Assert.Equal("firefox", s.Name);
        Assert.Equal(912384L * 1024, s.RssBytes);
    }

    [Fact]
    public void Kernel_thread_has_zero_rss()
    {
        var s = ProcStatusParser.Parse(Fixture.Read("status-kthread.txt"));
        Assert.NotNull(s);
        Assert.Equal("kworker/0:1H", s.Name);
        Assert.Equal(0, s.RssBytes);
    }

    [Fact]
    public void Without_name_returns_null() =>
        Assert.Null(ProcStatusParser.Parse(Fixture.Read("status-no-name.txt")));

    [Fact]
    public void Empty_returns_null() => Assert.Null(ProcStatusParser.Parse(""));
}
