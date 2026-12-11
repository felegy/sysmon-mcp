using SysMon.Hosting;
using SysMon.Monitor;
using SysMon.Protocol;

namespace SysMon.Push;

/// <summary>
/// Fan-out of health changes to a bounded set of subscribers, each with a bounded queue. The monitor thread only
/// ever calls <see cref="OnChanged"/>, which never blocks: it enqueues with TryWrite and drops a subscriber whose
/// queue is full.
/// </summary>
public sealed class SubscriberHub(Log log, int maxSubscribers = 32, int queueCapacity = 16)
{
    private readonly Lock _lock = new();
    private readonly List<Subscriber> _subscribers = [];
    private int _nextId;
    private bool _closed;

    public int Count
    {
        get
        {
            lock (_lock) return _subscribers.Count;
        }
    }

    /// <summary>False when the hub is full (the caller answers 503) or already shut down.</summary>
    public bool TryAdd(SubscriptionKind kind, byte[]? listenRawId, out Subscriber subscriber)
    {
        if (kind == SubscriptionKind.ModernListen && listenRawId is null)
            throw new ArgumentNullException(nameof(listenRawId));

        lock (_lock)
        {
            if (_closed || _subscribers.Count >= maxSubscribers)
            {
                subscriber = null!;
                return false;
            }

            subscriber = new Subscriber(++_nextId, kind, listenRawId, queueCapacity);
            _subscribers.Add(subscriber);
            return true;
        }
    }

    /// <summary>The HealthMonitor.Changed handler. Must not block.</summary>
    public void OnChanged(HealthChange change)
    {
        Subscriber[] targets;
        lock (_lock) targets = [.. _subscribers];
        if (targets.Length == 0) return;

        var status = change.To.ToWire();
        byte[]? legacy = null;

        foreach (var s in targets)
        {
            PushMessage message;
            if (s.Kind == SubscriptionKind.ModernListen)
            {
                message = new PushMessage(Messages.ResourceUpdated(s.RawId!, McpServer.HealthUri), "resources_updated", status);
            }
            else
            {
                legacy ??= Messages.LegacyStatus(change.To,
                    HealthReasons.Combine(change.To, change.Snapshot.Raw, change.Snapshot.Effective,
                        change.Snapshot.HeldAdvice));
                message = new PushMessage(legacy, "legacy_message", status);
            }

            if (s.TryEnqueue(message)) continue;
            if (s.EndedBecause is not null) continue; // already ending for another reason
            Remove(s, EndReason.Overflow);
        }
    }

    /// <summary>Removes and completes the subscriber. Only the first call has an effect (and logs).</summary>
    public void Remove(Subscriber subscriber, EndReason reason)
    {
        bool removed;
        lock (_lock) removed = _subscribers.Remove(subscriber);
        if (!removed) return;
        subscriber.Complete(reason);
        log.SubscriptionClosed(subscriber.Kind.Wire(), subscriber.Id, reason.Wire());
    }

    /// <summary>The active modern listen with this raw id (byte-sequence equality), or null.</summary>
    public Subscriber? FindListen(byte[] rawId)
    {
        lock (_lock)
        {
            foreach (var s in _subscribers)
                if (s.Kind == SubscriptionKind.ModernListen && s.RawId!.AsSpan().SequenceEqual(rawId)) return s;
        }

        return null;
    }

    /// <summary>Ends every subscription with the reason and refuses new ones.</summary>
    public void CompleteAll(EndReason reason)
    {
        Subscriber[] all;
        lock (_lock)
        {
            _closed = true;
            all = [.. _subscribers];
            _subscribers.Clear();
        }

        foreach (var s in all)
        {
            s.Complete(reason);
            log.SubscriptionClosed(s.Kind.Wire(), s.Id, reason.Wire());
        }
    }
}
