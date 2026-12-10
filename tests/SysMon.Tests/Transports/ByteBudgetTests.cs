using SysMon.Transports.Http;

namespace SysMon.Tests.Transports;

public class ByteBudgetTests
{
    [Fact]
    public void Rents_until_the_cap_and_returns_on_dispose()
    {
        var b = new ByteBudget(100);
        var first = b.TryRent(60);
        Assert.NotNull(first);
        Assert.False(first.IsRejected);
        Assert.True(first.Buffer.Length >= 60);
        Assert.Equal(40, b.Available);

        Assert.True(b.TryRent(41)!.IsRejected);
        Assert.Equal(40, b.Available); // a rejection takes nothing

        first.Dispose();
        first.Dispose(); // idempotent
        Assert.Equal(100, b.Available);
    }

    [Fact]
    public void Empty_body_needs_no_lease()
    {
        Assert.Null(new ByteBudget(10).TryRent(0));
    }

    [Fact]
    public void Large_buffers_are_reused_instead_of_allocated_again()
    {
        var b = new ByteBudget(8 * 1024 * 1024);
        var first = b.TryRent(1_000_000)!;
        var array = first.Buffer;
        first.Dispose();

        using var second = b.TryRent(999_000)!;
        Assert.Same(array, second.Buffer);
    }

    [Fact]
    public void Concurrent_rents_never_overcommit()
    {
        var b = new ByteBudget(1000);
        var granted = new System.Collections.Concurrent.ConcurrentBag<BodyLease>();
        Parallel.For(0, 200, _ =>
        {
            if (b.TryRent(10) is { IsRejected: false } lease) granted.Add(lease);
        });
        Assert.Equal(100, granted.Count);
        Assert.Equal(0, b.Available);
        foreach (var lease in granted) lease.Dispose();
        Assert.Equal(1000, b.Available);
    }
}
