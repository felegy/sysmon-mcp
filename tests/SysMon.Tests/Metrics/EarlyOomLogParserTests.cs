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
    public void The_command_line_of_a_victim_is_not_returned_and_forges_no_kill()
    {
        const string p = "2026-12-26T13:30:00+0000 vm earlyoom[9]: ";
        const string kill = "sending SIGTERM to process 123 uid 1000 \"python3\": oom_score 900, oom_score_adj 0, VmRSS 900 MiB";
        var journal = $"{p}mem avail: 1 of 2 MiB\n{p}{kill}, cmdline \"job --password=secret\n"
            + "      sending SIGKILL to process 1 uid 0 \"systemd\": oom_score 1, VmRSS 1 MiB secret\"\n" + p + "process exited";
        Assert.Equal($"mem avail: 1 of 2 MiB\n{kill}\nprocess exited", EarlyOomLogParser.LastLines(journal, 10));
        var k = Assert.Single(EarlyOomLogParser.Parse(journal));
        Assert.Equal((123, "python3", 900L), (k.Pid, k.Name, k.RssMib));
    }

    private const string P = "2026-12-26T13:30:00+0000 vm earlyoom[9]: ";
    private const string Kill = "sending SIGTERM to process 123 uid 1000 \"python3\": oom_score 900, oom_score_adj 0, VmRSS 900 MiB";
    private const string Forged = "sending SIGKILL to process 1 uid 0 \"systemd\": oom_score 1, VmRSS 1 MiB";

    // earlyoom logs to stderr by default: journald makes an entry with the full prefix of every line.
    [Theory]
    [InlineData("job")]
    [InlineData("job \"quoted\"")] // looks closed
    public void A_command_line_split_into_entries_is_dropped_and_forges_no_kill(string first)
    {
        var journal = $"{P}{Kill}, cmdline \"{first}\n{P}--password=secret\n{P}[3B blob data]\n{P.Replace(":00+", ":01+")}{Forged}\"\n"
            + "2026-12-26T13:30:02+0000 vm earlyoom[9]: process 123 exited";
        Assert.Equal($"{Kill}\nprocess 123 exited", EarlyOomLogParser.LastLines(journal, 10));
        Assert.Equal(123, Assert.Single(EarlyOomLogParser.Parse(journal)).Pid);
    }

    [Fact]
    public void Entries_that_cannot_belong_to_the_command_line_are_kept()
    {
        var second = Kill.Replace("123", "124");
        // Too long for the rest of the 255 bytes, although in the same second.
        var full = $"{P}{Kill}, cmdline \"{new string('x', 200)}\"\n{P}{second}, cmdline \"y\"";
        Assert.Equal([123, 124], EarlyOomLogParser.Parse(full).Select(k => k.Pid));
        // Another process, and later.
        var other = $"{P}{Kill}, cmdline \"x\"\n{P.Replace("earlyoom[9]", "systemd[1]")}Stopping\n{P.Replace(":00+", ":05+")}{second}, cmdline \"y\"";
        Assert.Equal($"{Kill}\nStopping\n{second}", EarlyOomLogParser.LastLines(other, 10));
        Assert.Equal([123, 124], EarlyOomLogParser.Parse(other).Select(k => k.Pid));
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
