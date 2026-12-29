using System.Buffers;

namespace SysMon.Transports.Http;

/// <summary>
/// Request body buffers: a shared cap on body bytes held at once, and a private pool the buffers come from.
/// <list type="bullet">
/// <item>The cap: a body buffer is allocated from Content-Length before the body arrives, so without it the connection
/// limit times the body limit (256 x 64 KiB) is reachable by any local client and drives the service to its MemoryMax.</item>
/// <item>The pool: arrays of 85 KB and more (up to 0.11.6 a body had up to 1 MB) land on the large object heap, which the GC collects rarely, so even capped traffic
/// piled up tens of MB of garbage on the test VM. Pooled arrays are reused instead; the pool keeps at most a few arrays
/// per size, so what it retains stays near the cap.</item>
/// </list>
/// </summary>
public sealed class ByteBudget
{
    /// <summary>Covers the largest body.</summary>
    private const int MaxPooledArray = 64 * 1024;

    private readonly ArrayPool<byte> _pool;
    private long _available;

    public ByteBudget(long capacity)
    {
        Capacity = capacity;
        _available = capacity;
        var perBucket = (int)Math.Clamp(capacity / MaxPooledArray, 1, 64);
        _pool = ArrayPool<byte>.Create(MaxPooledArray, perBucket);
    }

    public long Capacity { get; }

    public long Available => Interlocked.Read(ref _available);

    /// <summary>
    /// Takes <paramref name="bytes"/> from the cap and rents a buffer of at least that size; never blocks. Returns
    /// null for an empty body and <see cref="BodyLease.IsRejected"/> when the cap is exhausted.
    /// </summary>
    public BodyLease? TryRent(int bytes)
    {
        if (bytes <= 0) return null;
        while (true)
        {
            var current = Interlocked.Read(ref _available);
            if (current < bytes) return BodyLease.Rejected;
            if (Interlocked.CompareExchange(ref _available, current - bytes, current) == current)
                return new BodyLease(this, bytes, _pool.Rent(bytes));
        }
    }

    internal void Return(int bytes, byte[] buffer)
    {
        _pool.Return(buffer);
        Interlocked.Add(ref _available, bytes);
    }
}

/// <summary>
/// A rented body buffer and its bytes in the cap. Dispose returns both; disposing twice is harmless. After Dispose the
/// buffer belongs to the pool again and must not be read.
/// </summary>
public sealed class BodyLease : IDisposable
{
    private ByteBudget? _budget;
    private readonly int _bytes;

    internal BodyLease(ByteBudget? budget, int bytes, byte[] buffer)
    {
        _budget = budget;
        _bytes = bytes;
        Buffer = buffer;
    }

    /// <summary>The marker for "the cap is exhausted"; it holds nothing.</summary>
    internal static BodyLease Rejected { get; } = new(null, 0, []);

    public bool IsRejected => ReferenceEquals(this, Rejected);

    /// <summary>At least as long as the body; only the first Content-Length bytes are meaningful.</summary>
    public byte[] Buffer { get; }

    public void Dispose() => Interlocked.Exchange(ref _budget, null)?.Return(_bytes, Buffer);
}
