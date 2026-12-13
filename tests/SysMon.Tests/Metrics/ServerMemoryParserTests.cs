using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class ServerMemoryParserTests
{
    [Fact]
    public void Parses_rss_and_peak_in_bytes() =>
        Assert.Equal(new ServerMemory(18432L * 1024, 20480L * 1024),
            ServerMemoryParser.Parse("Name:\tx\nVmHWM:\t   20480 kB\nVmRSS:\t   18432 kB\n"));

    [Fact]
    public void A_missing_peak_falls_back_to_rss() =>
        Assert.Equal(new ServerMemory(1024, 1024), ServerMemoryParser.Parse("VmRSS:\t1 kB\n"));

    [Fact]
    public void A_peak_below_rss_is_raised_to_rss() =>
        Assert.Equal(new ServerMemory(4096, 4096), ServerMemoryParser.Parse("VmHWM:\t3 kB\nVmRSS:\t4 kB\n"));

    [Theory]
    [InlineData("")]
    [InlineData("Name:\tx\nVmHWM:\t5 kB\n")]
    [InlineData("VmRSS:\tlots kB\n")]
    public void Without_a_usable_rss_returns_null(string content) => Assert.Null(ServerMemoryParser.Parse(content));

    [Fact]
    public void The_reader_takes_it_from_proc_self_status()
    {
        var reader = new MetricsReader(new ProcFs(Path.Combine(Fixture.Dir, "root")));
        Assert.Equal(new ServerMemory(18432L * 1024, 20480L * 1024), reader.OwnMemory());
    }

    [Fact]
    public void The_reader_gives_null_when_the_file_is_missing()
    {
        var reader = new MetricsReader(new ProcFs(Path.Combine(Fixture.Dir, "no-such-root")));
        Assert.Null(reader.OwnMemory());
    }
}
