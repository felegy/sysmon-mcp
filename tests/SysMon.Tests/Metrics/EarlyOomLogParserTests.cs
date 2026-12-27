using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class EarlyOomLogParserTests
{
    private static IReadOnlyList<EarlyOomKill> Fixtured() => EarlyOomLogParser.Parse(Fixture.Read("earlyoom-journal.txt"));

    [Fact]
    public void Extracts_only_kill_lines_in_order()
    {
        var k = Fixtured();
        Assert.Equal([1234, 2222, 3333, 4444], k.Select(x => x.Pid));
    }

    [Fact]
    public void Parses_uid_form_with_badness()
    {
        var k = Assert.Single(EarlyOomLogParser.Parse(Line("12:15:06", "SIGTERM", 1234, "stress-ng", uid: 1000, rss: 3200)));
        Assert.Equal(new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGTERM", 1234, "stress-ng", 3200, 1000), k);
    }

    [Fact]
    public void Parses_sigkill_oom_score_and_fractional_timestamp()
    {
        var k = Assert.Single(EarlyOomLogParser.Parse(
            "2026-12-10T12:15:12.345678+0000 vm earlyoom[512]: sending SIGKILL to process 1234 uid 1000 \"stress-ng\": oom_score 900, VmRSS 3100 MiB"));
        Assert.Equal("SIGKILL", k.Signal);
        Assert.Equal("2026-12-10T12:15:12.345678+0000", k.At);
        Assert.Equal(3100, k.RssMib);
    }

    private static string Line(string at, string signal, int pid, string name, int? uid = null, int rss = 5) =>
        $"2026-12-10T{at}+0000 vm earlyoom[512]: sending {signal} to process {pid}{(uid is null ? "" : " uid " + uid)} \"{name}\": badness 900, VmRSS {rss} MiB";

    private static (string?, string, int)[] Kills(params string[] lines) =>
        [.. EarlyOomLogParser.Parse(string.Join('\n', lines)).Select(k => (k.At?[11..19], k.Signal, k.Pid))];

    [Fact]
    public void Sigterm_and_sigkill_to_one_process_are_one_kill_with_the_first_time_and_the_last_signal()
    {
        Assert.Equal(new EarlyOomKill("2026-12-10T12:15:06+0000", "SIGKILL", 1234, "stress-ng", 3200, 1000), Fixtured()[0]);
    }

    [Fact]
    public void Lines_of_other_processes_in_between_do_not_split_a_kill()
    {
        Assert.Equal([("12:15:00", "SIGKILL", 1), ("12:15:03", "SIGTERM", 2)],
            Kills(Line("12:15:00", "SIGTERM", 1, "a"), Line("12:15:03", "SIGTERM", 2, "a"), Line("12:15:06", "SIGKILL", 1, "a")));
    }

    [Fact]
    public void A_process_signalled_again_and_again_is_one_kill_and_sigkill_stays()
    {
        Assert.Equal([("12:15:00", "SIGKILL", 1)],
            Kills(Line("12:15:00", "SIGTERM", 1, "a"), Line("12:15:20", "SIGKILL", 1, "a"), Line("12:15:40", "SIGTERM", 1, "a"),
                Line("12:16:00", "SIGTERM", 1, "a")));
    }

    [Theory]
    [InlineData("12:15:30", 1, "a", 7, 1)]
    [InlineData("12:15:31", 1, "a", 7, 2)] // too late: the pid may be another process by now
    [InlineData("12:15:02", 2, "a", 7, 2)]
    [InlineData("12:15:02", 1, "b", 7, 2)]
    [InlineData("12:15:02", 1, "a", 8, 2)]
    [InlineData("12:15:02", 1, "a", null, 1)]
    public void Only_the_same_process_within_30_seconds_is_joined(string at, int pid, string name, int? uid, int kills)
    {
        Assert.Equal(kills, Kills(Line("12:15:00", "SIGTERM", 1, "a", uid: 7), Line(at, "SIGKILL", pid, name, uid)).Length);
    }

    [Fact]
    public void Lines_without_a_time_are_not_joined()
    {
        const string noTime = "sending SIGTERM to process 1 \"a\": badness 5, VmRSS 12 MiB";
        Assert.Equal(3, Kills(noTime, noTime, Line("12:15:00", "SIGKILL", 1, "a")).Length);
    }

    [Fact]
    public void Parses_old_format_without_uid_and_names_with_spaces()
    {
        var k = Fixtured()[1];
        Assert.Equal("old name", k.Name);
        Assert.Equal(2222, k.Pid);
        Assert.Equal(1500, k.RssMib);
    }

    [Fact]
    public void Missing_vmrss_gives_null_rss()
    {
        var k = Fixtured()[2];
        Assert.Equal("nornss", k.Name);
        Assert.Null(k.RssMib);
    }

    [Fact]
    public void Missing_timestamp_gives_null_at()
    {
        var k = Fixtured()[3];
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
