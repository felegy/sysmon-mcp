using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class EarlyOomLogParserTests
{
    private static IReadOnlyList<EarlyOomKill> Fixtured() => EarlyOomLogParser.Parse(Fixture.Read("earlyoom-journal.txt"));

    [Fact]
    public void Extracts_only_kill_lines_in_order()
    {
        var k = Fixtured();
        Assert.Equal([1234, 1234, 2222, 3333, 4444], k.Select(x => x.Pid));
    }

    [Fact]
    public void Parses_uid_form_with_badness()
    {
        var k = Fixtured()[0];
        Assert.Equal(new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGTERM", 1234, "stress-ng", 3200, 1000), k);
    }

    [Fact]
    public void Parses_sigkill_oom_score_and_fractional_timestamp()
    {
        var k = Fixtured()[1];
        Assert.Equal("SIGKILL", k.Signal);
        Assert.Equal("2026-12-10T12:15:12.345678+0000", k.At);
        Assert.Equal(3100, k.RssMib);
    }

    [Fact]
    public void Parses_old_format_without_uid_and_names_with_spaces()
    {
        var k = Fixtured()[2];
        Assert.Equal("old name", k.Name);
        Assert.Equal(2222, k.Pid);
        Assert.Equal(1500, k.RssMib);
    }

    [Fact]
    public void Missing_vmrss_gives_null_rss()
    {
        var k = Fixtured()[3];
        Assert.Equal("nornss", k.Name);
        Assert.Null(k.RssMib);
    }

    [Fact]
    public void Missing_timestamp_gives_null_at()
    {
        var k = Fixtured()[4];
        Assert.Null(k.At);
        Assert.Equal(12, k.RssMib);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("garbage")]
    [InlineData("sending SIGTERM to process")]
    [InlineData("sending SIGTERM to process abc \"x\": badness 1")]
    [InlineData("sending SIGTERM to process 99999999999 \"x\": badness 1")]
    [InlineData("sending SIGTERM to process 12 no quotes here")]
    [InlineData("sending SIGTERM to process 12 \"unterminated")]
    [InlineData("sending SIGHUP to process 12 \"x\"")]
    [InlineData("sending SIG")]
    public void Garbage_and_empty_give_no_events(string? input)
    {
        Assert.Empty(EarlyOomLogParser.Parse(input));
    }

    [Fact]
    public void Bad_rss_is_null_not_a_failure()
    {
        var k = Assert.Single(EarlyOomLogParser.Parse("sending SIGKILL to process 7 \"x\": VmRSS 99999999999999999999 MiB"));
        Assert.Null(k.RssMib);
        Assert.Equal(7, k.Pid);
    }

    [Fact]
    public void LastLines_keeps_last_n_and_strips_prefix()
    {
        var text = EarlyOomLogParser.LastLines(Fixture.Read("earlyoom-journal.txt"), 2);
        Assert.Equal("sending SIGHUP to process 5555 \"nope\": badness 1\nprocess 1234 exited", text);
        Assert.Equal("", EarlyOomLogParser.LastLines(null, 10));
        Assert.Equal("-- Boot abc --", EarlyOomLogParser.LastLines("-- Boot abc --\n", 10));
    }
}
