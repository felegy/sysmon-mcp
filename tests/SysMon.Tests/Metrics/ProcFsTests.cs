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
    public void ReadText_reads_empty_large_and_multibyte_files_whole()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-procfs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "proc"));
        try
        {
            var fs = new ProcFs(dir);
            File.WriteAllText(Path.Combine(dir, "proc", "empty"), "");
            Assert.Equal("", fs.ReadText("proc/empty"));

            // Longer than the first buffer (8 KiB), with two-byte characters that straddle every power-of-two boundary.
            var big = string.Concat(Enumerable.Repeat("Vm\u00e9r\u00fck 0123456789\n", 20_000));
            File.WriteAllText(Path.Combine(dir, "proc", "big"), big);
            Assert.Equal(big, fs.ReadText("proc/big"));

            Assert.Null(fs.ReadText("proc"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ReadText_reads_the_real_proc_self_status()
    {
        var text = new ProcFs().ReadText("proc/self/status");
        Assert.NotNull(text);
        Assert.Contains("VmRSS:", text, StringComparison.Ordinal);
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
