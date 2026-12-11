using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class DiskStatsParserTests
{
    [Fact]
    public void Reads_io_ticks_of_the_extended_20_field_format_and_skips_virtual_devices()
    {
        var d = DiskStatsParser.Parse(Fixture.Read("diskstats.txt")).ToDictionary(x => x.Name, x => x.IoTicksMs);
        Assert.Equal(123456, d["nvme0n1"]);
        Assert.Equal(20, d["nvme0n1p1"]); // the parser cannot tell partitions apart, the reader does via /sys/block
        Assert.Equal(100000, d["dm-0"]);
        Assert.Equal(33, d["sda"]);
        Assert.DoesNotContain("loop0", d.Keys);
        Assert.DoesNotContain("zram0", d.Keys);
        Assert.DoesNotContain("ram0", d.Keys);
    }

    [Fact]
    public void Classic_14_token_format_works_and_short_partition_lines_are_skipped()
    {
        var d = DiskStatsParser.Parse(Fixture.Read("diskstats-classic.txt"));
        var only = Assert.Single(d);
        Assert.Equal(new DiskIoStat("sda", 33), only);
    }

    [Fact]
    public void Garbage_is_tolerated()
    {
        var d = DiskStatsParser.Parse(Fixture.Read("diskstats-garbage.txt"));
        Assert.Equal(["sde"], d.Select(x => x.Name));
        Assert.Equal(77, d[0].IoTicksMs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("not a diskstats file")]
    public void Empty_or_nonsense_gives_no_devices(string text) => Assert.Empty(DiskStatsParser.Parse(text));
}

public class DiskIoSnapshotTests
{
    private static readonly DateTimeOffset T = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static DiskIoSnapshot S(double seconds, params (string, long)[] ticks) =>
        new(T.AddSeconds(seconds), ticks.ToDictionary(x => x.Item1, x => x.Item2));

    [Fact]
    public void Utilisation_is_delta_ticks_over_delta_wall_time()
    {
        // 500 ms of I/O in 2 s = 25 %; the busier device wins.
        Assert.Equal(25, DiskIoSnapshot.Busiest(S(0, ("a", 1000), ("b", 0)), S(2, ("a", 1500), ("b", 100)))!.Value, 6);
    }

    [Fact]
    public void Idle_is_zero_and_values_are_clamped_to_100()
    {
        Assert.Equal(0, DiskIoSnapshot.Busiest(S(0, ("a", 5)), S(1, ("a", 5))));
        Assert.Equal(100, DiskIoSnapshot.Busiest(S(0, ("a", 0)), S(1, ("a", 1500))));
    }

    [Fact]
    public void A_counter_that_went_backwards_is_skipped_and_all_backwards_is_null()
    {
        Assert.Equal(10, DiskIoSnapshot.Busiest(S(0, ("a", 900), ("b", 0)), S(1, ("a", 10), ("b", 100)))!.Value, 6);
        Assert.Null(DiskIoSnapshot.Busiest(S(0, ("a", 900)), S(1, ("a", 10))));
    }

    [Fact]
    public void No_common_device_or_no_positive_window_is_null()
    {
        Assert.Null(DiskIoSnapshot.Busiest(S(0, ("a", 1)), S(1, ("b", 2))));
        Assert.Null(DiskIoSnapshot.Busiest(S(1, ("a", 1)), S(1, ("a", 2))));
        Assert.Null(DiskIoSnapshot.Busiest(S(2, ("a", 1)), S(1, ("a", 2))));
    }
}
