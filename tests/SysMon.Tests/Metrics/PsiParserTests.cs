using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class PsiParserTests
{
    [Fact]
    public void Parses_real_memory_sample()
    {
        var p = PsiParser.Parse(Fixture.Read("psi-memory.txt"));
        Assert.NotNull(p);
        Assert.NotNull(p.Some);
        Assert.NotNull(p.Full);
        Assert.Equal(0.04, p.Some.Avg10);
        Assert.Equal(0.25, p.Some.Avg60);
        Assert.Equal(0.15, p.Some.Avg300);
        Assert.Equal(65155352L, p.Some.TotalUs);
        Assert.Equal(0.04, p.Full.Avg10);
    }

    [Fact]
    public void Cpu_with_only_some_line_has_null_full()
    {
        var p = PsiParser.Parse(Fixture.Read("psi-cpu-some-only.txt"));
        Assert.NotNull(p);
        Assert.NotNull(p.Some);
        Assert.Null(p.Full);
        Assert.Equal(0.67, p.Some.Avg10);
    }

    [Fact]
    public void High_pressure_sample()
    {
        var p = PsiParser.Parse(Fixture.Read("psi-memory-high.txt"));
        Assert.NotNull(p);
        Assert.Equal(37.12, p.Some!.Avg10);
        Assert.Equal(31.05, p.Full!.Avg10);
    }

    [Fact]
    public void Bad_full_line_is_skipped()
    {
        var p = PsiParser.Parse(Fixture.Read("psi-bad-full-line.txt"));
        Assert.NotNull(p);
        Assert.NotNull(p.Some);
        Assert.Null(p.Full);
    }

    [Theory]
    [InlineData("psi-garbage.txt")]
    public void Garbage_returns_null(string fixture) => Assert.Null(PsiParser.Parse(Fixture.Read(fixture)));

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    public void Empty_returns_null(string input) => Assert.Null(PsiParser.Parse(input));
}
