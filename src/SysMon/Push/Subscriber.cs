using System.Threading.Channels;

namespace SysMon.Push;

/// <summary>
/// One push consumer: a bounded queue the monitor thread writes to without ever blocking, and a single reader
/// (the transport's pump). When the subscription ends, <see cref="EndedBecause"/> says why and the channel completes.
/// </summary>
public sealed class Subscriber
{
    private readonly Channel<PushItem> _channel;
    private int _ended = -1;

    internal Subscriber(int id, SubscriptionKind kind, byte[]? rawId, int queueCapacity)
    {
        Id = id;
        Kind = kind;
        RawId = rawId;
        _channel = Channel.CreateBounded<PushItem>(new BoundedChannelOptions(queueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    }

    public int Id { get; }

    public SubscriptionKind Kind { get; }

    /// <summary>The JSON-RPC id of the listen request, exactly as received (ModernListen only).</summary>
    public byte[]? RawId { get; }

    public ChannelReader<PushItem> Reader => _channel.Reader;

    /// <summary>Why the subscription ended; null while it is active. The first reason wins.</summary>
    public EndReason? EndedBecause => _ended < 0 ? null : (EndReason)_ended;

    /// <summary>Never blocks: false when the queue is full or the subscription has ended.</summary>
    internal bool TryEnqueue(PushItem item) => _channel.Writer.TryWrite(item);

    /// <summary>
    /// Records the end reason, queues an <see cref="End"/> item if there is room (a full queue is the overflow case
    /// and the reason is still available through <see cref="EndedBecause"/>), then completes the channel.
    /// </summary>
    internal void Complete(EndReason reason)
    {
        if (Interlocked.CompareExchange(ref _ended, (int)reason, -1) != -1) return;
        _channel.Writer.TryWrite(new PushEnd(reason));
        _channel.Writer.TryComplete();
    }
}
