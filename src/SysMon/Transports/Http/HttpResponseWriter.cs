using System.Globalization;
using System.Text;

namespace SysMon.Transports.Http;

/// <summary>
/// Writes responses with <c>Connection: close</c>. Every write (including each SSE event) has its own timeout, so a
/// client that stops reading can never hold a task forever.
/// </summary>
public sealed class HttpResponseWriter(Stream stream, TimeSpan writeTimeout)
{
    /// <summary>A complete response with Content-Length. <paramref name="extraHeaders"/> are full "Name: value" lines.</summary>
    public Task WriteResponseAsync(
        int status, string? contentType, byte[]? body, CancellationToken ct, params string[] extraHeaders)
    {
        var sb = new StringBuilder(160);
        sb.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(Reason(status)).Append("\r\n");
        if (contentType is not null) sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        sb.Append("Content-Length: ").Append((body?.Length ?? 0).ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("Connection: close\r\n");
        if (status == 405) sb.Append("Allow: GET, POST\r\n");
        if (status == 401) sb.Append("WWW-Authenticate: Bearer\r\n");
        foreach (var h in extraHeaders) sb.Append(h).Append("\r\n");
        sb.Append("\r\n");

        var head = Encoding.Latin1.GetBytes(sb.ToString());
        var all = body is null or { Length: 0 } ? head : [.. head, .. body];
        return WriteAsync(all, ct);
    }

    /// <summary>The SSE response head (close-delimited body, no chunking) followed by the first event bytes.</summary>
    public Task WriteSseStartAsync(byte[] firstEvent, CancellationToken ct)
    {
        var head = Encoding.Latin1.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\n"
            + "X-Accel-Buffering: no\r\nConnection: close\r\n\r\n");
        return WriteAsync([.. head, .. firstEvent], ct);
    }

    /// <summary>Raw bytes with the per-write timeout; throws OperationCanceledException on timeout.</summary>
    public async Task WriteAsync(byte[] data, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(writeTimeout);
        await stream.WriteAsync(data, cts.Token).ConfigureAwait(false);
        await stream.FlushAsync(cts.Token).ConfigureAwait(false);
    }

    public static byte[] SseData(byte[] json) => [.. "data: "u8, .. json, .. "\n\n"u8];

    public static byte[] SseKeepalive { get; } = ":\n\n"u8.ToArray();

    internal static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        406 => "Not Acceptable",
        408 => "Request Timeout",
        411 => "Length Required",
        413 => "Payload Too Large",
        415 => "Unsupported Media Type",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    };
}
