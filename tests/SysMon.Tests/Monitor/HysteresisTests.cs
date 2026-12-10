using SysMon.Monitor;
using static SysMon.Monitor.HealthStatus;

namespace SysMon.Tests.Monitor;

public sealed class HysteresisTests
{
    private static void Feed(Hysteresis h, params HealthStatus[] samples)
    {
        foreach (var s in samples) h.Step(s);
    }

    [Fact]
    public void Starts_ok_and_ok_samples_do_not_change()
    {
        var h = new Hysteresis();
        Assert.Equal(Ok, h.Current);
        Assert.False(h.Step(Ok));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Invalid_calm_count_throws(int n) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Hysteresis(n));

    [Fact]
    public void Escalates_immediately()
    {
        var h = new Hysteresis();
        Assert.True(h.Step(Warn));
        Assert.Equal(Warn, h.Current);
        Assert.True(h.Step(Critical));
        Assert.Equal(Critical, h.Current);
        Assert.False(h.Step(Critical));
    }

    [Fact]
    public void Ok_to_critical_directly()
    {
        var h = new Hysteresis();
        Assert.True(h.Step(Critical));
        Assert.Equal(Critical, h.Current);
    }

    [Fact]
    public void Needs_exactly_five_calm_samples()
    {
        var h = new Hysteresis();
        h.Step(Warn);
        for (var i = 0; i < 4; i++) Assert.False(h.Step(Ok));
        Assert.Equal(Warn, h.Current);
        Assert.True(h.Step(Ok));
        Assert.Equal(Ok, h.Current);
    }

    [Fact]
    public void Equal_sample_resets_the_count()
    {
        var h = new Hysteresis();
        h.Step(Warn);
        Feed(h, Ok, Ok, Ok, Ok);
        h.Step(Warn);
        Feed(h, Ok, Ok, Ok, Ok);
        Assert.Equal(Warn, h.Current);
        Assert.True(h.Step(Ok));
        Assert.Equal(Ok, h.Current);
    }

    [Fact]
    public void Escalation_resets_the_count()
    {
        var h = new Hysteresis();
        h.Step(Critical);
        Feed(h, Warn, Warn, Warn, Warn);
        h.Step(Critical);
        Feed(h, Warn, Warn, Warn, Warn);
        Assert.Equal(Critical, h.Current);
    }

    [Fact]
    public void Worst_raw_in_calm_run_becomes_the_new_level()
    {
        var h = new Hysteresis();
        h.Step(Critical);
        Feed(h, Warn, Ok, Ok, Ok);
        Assert.True(h.Step(Ok));
        Assert.Equal(Warn, h.Current);
    }

    [Fact]
    public void Worst_is_remembered_even_when_it_comes_first_or_last()
    {
        var h = new Hysteresis();
        h.Step(Critical);
        Feed(h, Ok, Ok, Ok, Ok);
        h.Step(Warn);
        Assert.Equal(Warn, h.Current);

        var h2 = new Hysteresis();
        h2.Step(Critical);
        Feed(h2, Ok, Ok, Ok, Ok, Ok);
        Assert.Equal(Ok, h2.Current);
    }

    [Fact]
    public void Calm_run_worst_does_not_leak_into_the_next_run()
    {
        var h = new Hysteresis();
        h.Step(Critical);
        Feed(h, Warn, Ok, Ok, Ok, Ok); // -> Warn
        Assert.Equal(Warn, h.Current);
        Feed(h, Ok, Ok, Ok, Ok);
        Assert.True(h.Step(Ok));
        Assert.Equal(Ok, h.Current);
    }

    [Fact]
    public void Flapping_warn_ok_never_deescalates()
    {
        var h = new Hysteresis();
        h.Step(Warn);
        for (var i = 0; i < 100; i++)
        {
            Feed(h, Ok, Ok, Ok, Ok);
            Assert.False(h.Step(Warn));
        }
        Assert.Equal(Warn, h.Current);
    }

    [Fact]
    public void Ok_critical_warn_sequence()
    {
        var h = new Hysteresis(3);
        Assert.False(h.Step(Ok));
        Assert.True(h.Step(Critical));
        Assert.False(h.Step(Warn));
        Assert.False(h.Step(Warn));
        Assert.True(h.Step(Warn));
        Assert.Equal(Warn, h.Current);
        Assert.False(h.Step(Ok));
        Assert.False(h.Step(Ok));
        Assert.True(h.Step(Ok));
        Assert.Equal(Ok, h.Current);
    }

    [Fact]
    public void Custom_calm_count_of_one_deescalates_at_once()
    {
        var h = new Hysteresis(1);
        h.Step(Critical);
        Assert.True(h.Step(Warn));
        Assert.Equal(Warn, h.Current);
    }
}
