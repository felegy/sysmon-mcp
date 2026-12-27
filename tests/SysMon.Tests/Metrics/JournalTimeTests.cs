using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class JournalTimeTests
{
    [Fact]
    public void Journal_timestamps_without_a_colon_in_the_offset_parse()
    {
        Assert.True(JournalTime.TryParse("2026-12-10T12:15:06+0000", out var a));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 15, 6, TimeSpan.Zero), a);
        Assert.True(JournalTime.TryParse("2026-12-10T12:15:12.345678+0200", out var b));
        Assert.Equal(TimeSpan.FromHours(2), b.Offset);
        Assert.True(JournalTime.TryParse("2026-12-10T12:15:06Z", out _));
        Assert.False(JournalTime.TryParse(null, out _));
        Assert.False(JournalTime.TryParse("yesterday-ish", out _));
    }
}
