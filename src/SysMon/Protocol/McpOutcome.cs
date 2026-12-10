namespace SysMon.Protocol;

/// <summary>What the dispatcher learned about a request, for the transport's diagnostics log (spec section 9).</summary>
public sealed record RequestLog(
    Era? Era,
    string? Version,
    string? Method,
    string? ClientName,
    string? ClientVersion,
    int? ErrorCode)
{
    public static RequestLog Empty { get; } = new(null, null, null, null, null, null);
}

/// <summary>The transport-independent result of handling one incoming message.</summary>
public abstract record McpOutcome(RequestLog Log);

/// <summary>A JSON-RPC response body with the HTTP status to use (stdio ignores the status).</summary>
public sealed record Reply(int HttpStatus, byte[] Body, RequestLog Log) : McpOutcome(Log);

/// <summary>Nothing to send back: HTTP 202 without a body, no output on stdio.</summary>
public sealed record Accepted(RequestLog Log) : McpOutcome(Log);

/// <summary>
/// A modern subscriptions/listen request. The transport opens the stream, sends <paramref name="AckMessage"/> first,
/// then pushes resources/updated for the honored URIs.
/// </summary>
public sealed record StartListen(
    byte[] RawId, Era Era, IReadOnlyList<string> HonoredUris, byte[] AckMessage, RequestLog Log) : McpOutcome(Log);

/// <summary>notifications/cancelled: end the listen request with this raw id (a no-op if there is none).</summary>
public sealed record CancelListen(byte[] RawId, RequestLog Log) : McpOutcome(Log);
