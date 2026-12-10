using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class ZramParserTests
{
    [Fact]
    public void Parses_real_sample()
    {
        var z = ZramParser.Parse("zram0", Fixture.Read("zram-mm_stat.txt"), Fixture.Read("zram-disksize.txt"));
        Assert.NotNull(z);
        Assert.Equal("zram0", z.Name);
        Assert.Equal(16519266304L, z.DiskSizeBytes);
        Assert.Equal(6141505536L, z.OrigDataBytes);
        Assert.Equal(1638373337L, z.ComprDataBytes);
        Assert.Equal(1673039872L, z.MemUsedBytes);
        Assert.NotNull(z.Ratio);
        Assert.InRange(z.Ratio.Value, 3.74, 3.76);
    }

    [Theory]
    [InlineData("zram-mm_stat-7col.txt")]
    [InlineData("zram-mm_stat-9col.txt")]
    public void Accepts_7_and_9_columns(string fixture)
    {
        var z = ZramParser.Parse("zram1", Fixture.Read(fixture), "1048576\n");
        Assert.NotNull(z);
        Assert.Equal(5836636160L, z.OrigDataBytes);
        Assert.Equal(1048576L, z.DiskSizeBytes);
    }

    [Fact]
    public void Zero_compressed_has_null_ratio()
    {
        var z = ZramParser.Parse("zram0", Fixture.Read("zram-mm_stat-zero-compressed.txt"), null);
        Assert.NotNull(z);
        Assert.Null(z.Ratio);
        Assert.Equal(0, z.DiskSizeBytes);
    }

    [Fact]
    public void One_page_device_has_null_ratio()
    {
        var z = ZramParser.Parse("zram0", Fixture.Read("zram-mm_stat-one-page.txt"), "1048576");
        Assert.NotNull(z);
        Assert.Equal(4096, z.OrigDataBytes);
        Assert.Equal(64, z.ComprDataBytes);
        Assert.Null(z.Ratio);
    }

    [Theory]
    [InlineData("zram-mm_stat-empty.txt")]
    [InlineData("zram-mm_stat-empty-nonzero-used.txt")]
    public void Empty_device_has_null_ratio(string fixture)
    {
        var z = ZramParser.Parse("zram0", Fixture.Read(fixture), "1048576");
        Assert.NotNull(z);
        Assert.Equal(0, z.OrigDataBytes);
        Assert.Null(z.Ratio);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zram-mm_stat-2col.txt")]
    [InlineData("1 two 3")]
    public void Too_few_or_bad_columns_return_null(string input)
    {
        var text = input.EndsWith(".txt", StringComparison.Ordinal) ? Fixture.Read(input) : input;
        Assert.Null(ZramParser.Parse("zram0", text, "1"));
    }

    [Fact]
    public void Bad_disksize_defaults_to_zero()
    {
        var z = ZramParser.Parse("zram0", "1 2 3", "nope");
        Assert.NotNull(z);
        Assert.Equal(0, z.DiskSizeBytes);
    }
}
