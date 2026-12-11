using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class ProcFsTests
{
    private static readonly ProcFs Fs = new(Path.Combine(Fixture.Dir, "root"));

    [Fact]
    public void ReadText_returns_content_and_null_for_missing()
    {
        Assert.StartsWith("0.", Fs.ReadText("proc/loadavg"));
        Assert.StartsWith("0.", Fs.ReadText("/proc/loadavg"));
        Assert.Null(Fs.ReadText("proc/pressure/cpu"));
        Assert.Null(Fs.ReadText("proc/4242/status"));
    }

    [Fact]
    public void Pids_lists_only_numeric_entries()
    {
        Assert.Equal([1, 2, 101, 102, 103, 104, 105, 777], Fs.Pids().Order().ToArray());
    }

    [Fact]
    public void ZramDevices_are_sorted_and_exclude_other_block_devices() =>
        Assert.Equal(["zram0", "zram1"], Fs.ZramDevices().ToArray());

    [Fact]
    public void Missing_root_yields_empty_enumerations()
    {
        var fs = new ProcFs(Path.Combine(Fixture.Dir, "does-not-exist"));
        Assert.Empty(fs.Pids());
        Assert.Empty(fs.ZramDevices());
        Assert.Null(fs.ReadText("proc/meminfo"));
    }
}
