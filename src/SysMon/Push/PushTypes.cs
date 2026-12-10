namespace SysMon.Push;

public enum SubscriptionKind
{
    /// <summary>Modern subscriptions/listen (HTTP SSE or stdio).</summary>
    ModernListen,

    /// <summary>Legacy standalone GET stream (HTTP).</summary>
    LegacyStream,

    /// <summary>Legacy push over stdio after initialize.</summary>
    LegacyStdio,
}

public enum EndReason
{
    ClientClosed,
    Cancelled,
    Overflow,
    Shutdown,
}

public static class PushLabels
{
    public static string Wire(this SubscriptionKind kind) => kind switch
    {
        SubscriptionKind.ModernListen => "modern_listen",
        SubscriptionKind.LegacyStream => "legacy_stream",
        _ => "legacy_stdio",
    };

    public static string Wire(this EndReason reason) => reason switch
    {
        EndReason.ClientClosed => "client_closed",
        EndReason.Cancelled => "cancelled",
        EndReason.Overflow => "overflow",
        _ => "shutdown",
    };
}

/// <summary>One queue entry: a message to write, or the end of the subscription.</summary>
public abstract record PushItem;

/// <param name="Json">One complete JSON-RPC message (no raw newlines).</param>
/// <param name="Kind">Log label: resources_updated or legacy_message.</param>
/// <param name="Status">The health status this push announces, in wire form, for the log line.</param>
public sealed record PushMessage(byte[] Json, string Kind, string Status) : PushItem;

public sealed record PushEnd(EndReason Reason) : PushItem;
