using SysMon.Transports.Http;

namespace SysMon.Tests.Transports;

public class ByteBudgetTests
{
    [Fact]
    public void Reserves_until_full_and_returns_on_dispose()
    {
        var b = new ByteBudget(100);
        var first = b.TryReserve(60);
        Assert.NotNull(first);
        Assert.False(first.IsRejected);
        Assert.Equal(40, b.Available);

        Assert.True(b.TryReserve(41)!.IsRejected);
        Assert.Equal(40, b.Available); // a rejection takes nothing

        first.Dispose();
        first.Dispose(); // idempotent
        Assert.Equal(100, b.Available);
    }

    [Fact]
    public void Zero_bytes_need_no_lease()
    {
        Assert.Null(new ByteBudget(10).TryReserve(0));
    }

    [Fact]
    public void Concurrent_reservations_never_overcommit()
    {
        var b = new ByteBudget(1000);
        var granted = 0;
        Parallel.For(0, 200, _ =>
        {
            if (b.TryReserve(10) is { IsRejected: false }) Interlocked.Increment(ref granted);
        });
        Assert.Equal(100, granted);
        Assert.Equal(0, b.Available);
    }
}
