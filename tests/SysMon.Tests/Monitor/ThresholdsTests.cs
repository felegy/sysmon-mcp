using SysMon.Monitor;

namespace SysMon.Tests.Monitor;

public sealed class ThresholdsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_input_gives_defaults_and_no_errors(string? spec)
    {
        var (value, errors) = Thresholds.Parse(spec);
        Assert.Equal(Thresholds.Default, value);
        Assert.Empty(errors);
    }

    [Fact]
    public void Defaults_match_the_spec()
    {
        var d = Thresholds.Default;
        Assert.Equal([20, 10, 15, 20, 10], [d.RamWarnPct, d.RamCritPct, d.SwapWarnPct, d.PsiSomeWarn, d.PsiFullCrit]);
    }

    [Fact]
    public void Io_busy_min_defaults_to_80_and_parses_within_0_to_100()
    {
        Assert.Equal(80, Thresholds.Default.IoBusyMin);
        var (v, errors) = Thresholds.Parse("io_busy_min=35.5");
        Assert.Empty(errors);
        Assert.Equal(35.5, v.IoBusyMin);
        Assert.Equal(0, Thresholds.Parse("io_busy_min=0").Value.IoBusyMin);
        Assert.Equal(100, Thresholds.Parse("io_busy_min=100").Value.IoBusyMin);
    }

    [Theory]
    [InlineData("io_busy_min=101")]
    [InlineData("io_busy_min=-1")]
    [InlineData("io_busy_min=x")]
    [InlineData("io_busy_min=")]
    public void Bad_io_busy_min_keeps_the_default_and_reports(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Equal(80, v.IoBusyMin);
        Assert.Single(errors);
    }

    [Fact]
    public void Io_queue_min_defaults_to_1_and_parses_decimals_within_0_to_1000()
    {
        Assert.Equal(1, Thresholds.Default.IoQueueMin);
        var (v, errors) = Thresholds.Parse("io_queue_min=2.5");
        Assert.Empty(errors);
        Assert.Equal(2.5, v.IoQueueMin);
        Assert.Equal(0, Thresholds.Parse("io_queue_min=0").Value.IoQueueMin);
        Assert.Equal(1000, Thresholds.Parse("io_queue_min=1000").Value.IoQueueMin);
    }

    [Theory]
    [InlineData("io_queue_min=1000.5")]
    [InlineData("io_queue_min=-0.1")]
    [InlineData("io_queue_min=x")]
    [InlineData("io_queue_min=")]
    public void Bad_io_queue_min_keeps_the_default_and_reports(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Equal(1, v.IoQueueMin);
        Assert.Single(errors);
    }

    [Fact]
    public void Congestion_is_queue_or_busy_and_a_zero_limit_disables_only_its_criterion()
    {
        var t = Thresholds.Default;
        Assert.True(t.Congested(5, 1.0));
        Assert.True(t.Congested(80, 0.1));
        Assert.False(t.Congested(79.9, 0.99));
        Assert.False(t.Congested(100 - 21, null));           // unknown queue never counts
        Assert.False((t with { IoBusyMin = 0 }).Congested(100, 0.5)); // busy criterion off
        Assert.False((t with { IoQueueMin = 0 }).Congested(10, 50));  // queue criterion off
        var off = t with { IoBusyMin = 0, IoQueueMin = 0 };
        Assert.True(off.IoGateOff);
        Assert.True(off.Congested(0, 0));
    }

    [Fact]
    public void Parses_all_keys_with_whitespace()
    {
        var (v, errors) = Thresholds.Parse(" ram_warn = 30 , ram_crit=5,swap_warn=25.5, psi_some_warn=40,psi_full_crit =12 ");
        Assert.Empty(errors);
        Assert.Equal(new Thresholds(30, 5, 25.5, 40, 12), v);
    }

    [Fact]
    public void Unknown_key_is_an_error_and_others_still_apply()
    {
        var (v, errors) = Thresholds.Parse("bogus=1,swap_warn=30");
        Assert.Single(errors);
        Assert.Contains("bogus", errors[0]);
        Assert.Equal(30, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=abc")]
    [InlineData("swap_warn=")]
    [InlineData("swap_warn=NaN")]
    [InlineData("swap_warn=Infinity")]
    [InlineData("swap_warn=1e999")]
    public void Unparsable_or_non_finite_value_keeps_default(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(15, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=-1")]
    [InlineData("swap_warn=100.1")]
    public void Out_of_range_value_keeps_default(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(15, v.SwapWarnPct);
    }

    [Theory]
    [InlineData("swap_warn=0", 0)]
    [InlineData("swap_warn=100", 100)]
    public void Range_bounds_are_inclusive(string spec, double expected)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Empty(errors);
        Assert.Equal(expected, v.SwapWarnPct);
    }

    [Fact]
    public void Missing_equals_is_an_error()
    {
        var (v, errors) = Thresholds.Parse("ram_warn");
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Fact]
    public void Decimal_comma_is_not_accepted_in_invariant_culture()
    {
        var (_, errors) = Thresholds.Parse("swap_warn=1,5");
        Assert.Single(errors); // "swap_warn=1" is valid; "5" has no '='
        Assert.Contains("missing '='", errors[0]);
    }

    [Theory]
    [InlineData("ram_crit=25")]
    [InlineData("ram_crit=20")]
    [InlineData("ram_warn=5")]
    public void Inverted_ram_thresholds_reset_both_to_defaults(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(20, v.RamWarnPct);
        Assert.Equal(10, v.RamCritPct);
    }

    [Fact]
    public void Inverted_ram_reset_keeps_other_valid_values()
    {
        var (v, errors) = Thresholds.Parse("ram_warn=5,ram_crit=8,psi_full_crit=33");
        Assert.Single(errors);
        Assert.Equal(20, v.RamWarnPct);
        Assert.Equal(33, v.PsiFullCrit);
    }

    [Fact]
    public void Garbage_never_throws()
    {
        var (v, errors) = Thresholds.Parse(",,=,=5,a=b=c,\t,ram_warn==");
        Assert.NotEmpty(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Fact]
    public void New_defaults_match_the_spec()
    {
        var d = Thresholds.Default;
        Assert.Equal([20, 10, 10, 5, 10], [d.IoFullWarn, d.IoNote, d.DiskWarnPct, d.DiskCritPct, d.InodeWarnPct]);
    }

    [Fact]
    public void Parses_the_io_and_disk_keys()
    {
        var (v, errors) = Thresholds.Parse("io_full_warn=3.5, disk_warn=25,disk_crit=8, inode_warn=0");
        Assert.Empty(errors);
        Assert.Equal([3.5, 25, 8, 0], [v.IoFullWarn, v.DiskWarnPct, v.DiskCritPct, v.InodeWarnPct]);
    }

    [Fact]
    public void Parses_io_note_and_zero_disables_it()
    {
        var (v, errors) = Thresholds.Parse("io_note=12.5");
        Assert.Empty(errors);
        Assert.Equal(12.5, v.IoNote);
        var (off, offErrors) = Thresholds.Parse("io_note=0");
        Assert.Empty(offErrors);
        Assert.Equal(0, off.IoNote);
    }

    [Theory]
    [InlineData("io_note=abc")]
    [InlineData("io_note=NaN")]
    [InlineData("io_note=-1")]
    [InlineData("io_note=101")]
    [InlineData("io_note=")]
    public void Bad_io_note_keeps_the_default_and_reports(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Theory]
    [InlineData("io_full_warn=abc")]
    [InlineData("io_full_warn=NaN")]
    [InlineData("io_full_warn=101")]
    [InlineData("disk_warn=-1")]
    [InlineData("disk_crit=1e999")]
    [InlineData("inode_warn=")]
    [InlineData("inode_warn=100.5")]
    public void Bad_new_values_keep_defaults_and_report(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Single(errors);
        Assert.Equal(Thresholds.Default, v);
    }

    [Theory]
    [InlineData("disk_crit=10")]
    [InlineData("disk_crit=20")]
    [InlineData("disk_warn=5")]
    [InlineData("disk_warn=3,disk_crit=3")]
    public void Disk_crit_not_below_disk_warn_resets_both_disk_keys(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec + ",io_full_warn=7");
        Assert.Single(errors);
        Assert.Contains("disk_crit", errors[0], StringComparison.Ordinal);
        Assert.Equal(10, v.DiskWarnPct);
        Assert.Equal(5, v.DiskCritPct);
        Assert.Equal(7, v.IoFullWarn);
    }

    [Theory]
    [InlineData("disk_warn=0,disk_crit=0", 20, 10, 0, 0)]
    [InlineData("ram_warn=0,ram_crit=0", 0, 0, 10, 5)]
    [InlineData("ram_warn=0,disk_warn=0", 0, 10, 0, 5)] // critical only
    [InlineData("ram_crit=0,disk_crit=0", 20, 0, 10, 0)] // warn only
    public void A_ram_or_disk_limit_of_0_is_kept(string spec, double ramWarn, double ramCrit, double diskWarn, double diskCrit)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Empty(errors);
        Assert.Equal([ramWarn, ramCrit, diskWarn, diskCrit], [v.RamWarnPct, v.RamCritPct, v.DiskWarnPct, v.DiskCritPct]);
    }

    [Fact]
    public void Disk_reset_does_not_touch_the_ram_pair()
    {
        var (v, errors) = Thresholds.Parse("ram_warn=30,ram_crit=15,disk_crit=50");
        Assert.Single(errors);
        Assert.Equal([30, 15], [v.RamWarnPct, v.RamCritPct]);
    }

    [Fact]
    public void Cpu_thresholds_default_to_50_and_parse_within_0_to_100()
    {
        Assert.Equal([50, 0], [Thresholds.Default.CpuNote, Thresholds.Default.CpuWarn]);
        var (v, errors) = Thresholds.Parse("cpu_note=40.5,cpu_warn=70");
        Assert.Empty(errors);
        Assert.Equal([40.5, 70], [v.CpuNote, v.CpuWarn]);
        var (off, offErrors) = Thresholds.Parse("cpu_note=0,cpu_warn=0");
        Assert.Empty(offErrors);
        Assert.Equal([0, 0], [off.CpuNote, off.CpuWarn]);
        Assert.Equal(100, Thresholds.Parse("cpu_warn=100").Value.CpuWarn);
    }

    [Theory]
    [InlineData("cpu_warn=101")]
    [InlineData("cpu_warn=-1")]
    [InlineData("cpu_warn=x")]
    [InlineData("cpu_warn=")]
    [InlineData("cpu_note=101")]
    [InlineData("cpu_note=NaN")]
    public void Bad_cpu_thresholds_keep_the_defaults_and_report(string spec)
    {
        var (v, errors) = Thresholds.Parse(spec);
        Assert.Equal(50, v.CpuNote);
        Assert.Equal(0, v.CpuWarn);
        Assert.Single(errors);
    }
}
