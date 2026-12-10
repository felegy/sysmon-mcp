namespace SysMon.Transports.Http;

/// <summary>
/// A shared cap on request body bytes held at once. A body buffer is allocated from Content-Length before the body
/// arrives, so without this cap the connection limit times the body limit (64 x 1 MB) is reachable by any local
/// client and drives the service to its MemoryMax.
/// </summary>
public sealed class ByteBudget(long capacity)
{
    private long _available = capacity;

    public long Capacity { get; } = capacity;

    public long Available => Interlocked.Read(ref _available);

    /// <summary>Takes <paramref name="bytes"/> if they are available; never blocks. The lease returns them once.</summary>
    public BodyLease? TryReserve(int bytes)
    {
        if (bytes <= 0) return null;
        while (true)
        {
            var current = Interlocked.Read(ref _available);
            if (current < bytes) return BodyLease.Rejected;
            if (Interlocked.CompareExchange(ref _available, current - bytes, current) == current)
                return new BodyLease(this, bytes);
        }
    }

    internal void Release(int bytes) => Interlocked.Add(ref _available, bytes);
}

/// <summary>Bytes taken from a <see cref="ByteBudget"/>. Dispose returns them; disposing twice is harmless.</summary>
public sealed class BodyLease : IDisposable
{
    private ByteBudget? _budget;
    private readonly int _bytes;

    internal BodyLease(ByteBudget? budget, int bytes)
    {
        _budget = budget;
        _bytes = bytes;
    }

    /// <summary>The marker for "not enough budget"; it holds nothing.</summary>
    internal static BodyLease Rejected { get; } = new(null, 0);

    public bool IsRejected => ReferenceEquals(this, Rejected);

    public void Dispose() => Interlocked.Exchange(ref _budget, null)?.Release(_bytes);
}
