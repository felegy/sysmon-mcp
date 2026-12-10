using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class LoadAvgParserTests
{
    [Fact]
    public void Parses_real_sample()
    {
        var l = LoadAvgParser.Parse(Fixture.Read("loadavg.txt"));
        Assert.NotNull(l);
        Assert.Equal(0.56, l.Load1);
        Assert.Equal(0.53, l.Load5);
        Assert.Equal(0.52, l.Load15);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.0 2.0")]
    [InlineData("a b c 1/2 3")]
    public void Malformed_returns_null(string input) => Assert.Null(LoadAvgParser.Parse(input));
}
