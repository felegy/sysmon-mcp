using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class MemInfoParserTests
{
    [Fact]
    public void Parses_real_sample()
    {
        var m = MemInfoParser.Parse(Fixture.Read("meminfo.txt"));
        Assert.NotNull(m);
        Assert.Equal(16132792L * 1024, m.TotalBytes);
        Assert.Equal(5550160L * 1024, m.AvailableBytes);
        Assert.Equal(16132092L * 1024, m.SwapTotalBytes);
        Assert.Equal(9237456L * 1024, m.SwapFreeBytes);
        Assert.InRange(m.AvailablePct, 34.3, 34.5);
        Assert.NotNull(m.SwapFreePct);
        Assert.InRange(m.SwapFreePct.Value, 57.2, 57.3);
    }

    [Fact]
    public void Without_swap_pct_is_null()
    {
        var m = MemInfoParser.Parse(Fixture.Read("meminfo-noswap.txt"));
        Assert.NotNull(m);
        Assert.Equal(0, m.SwapTotalBytes);
        Assert.Null(m.SwapFreePct);
    }

    [Fact]
    public void Missing_swap_lines_default_to_zero()
    {
        var m = MemInfoParser.Parse("MemTotal: 1000 kB\nMemAvailable: 500 kB\n");
        Assert.NotNull(m);
        Assert.Equal(0, m.SwapTotalBytes);
        Assert.Equal(0, m.SwapFreeBytes);
        Assert.Equal(50.0, m.AvailablePct);
    }

    [Fact]
    public void Missing_MemAvailable_returns_null() =>
        Assert.Null(MemInfoParser.Parse(Fixture.Read("meminfo-no-available.txt")));

    [Theory]
    [InlineData("")]
    [InlineData("garbage\nno colon here")]
    [InlineData("MemTotal: 0 kB\nMemAvailable: 0 kB\n")]
    [InlineData("MemTotal: abc kB\nMemAvailable: 5 kB\n")]
    public void Malformed_returns_null(string input) => Assert.Null(MemInfoParser.Parse(input));
}
