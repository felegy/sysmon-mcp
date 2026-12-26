using System.Globalization;
using System.Text;

namespace SysMon.Transports.Http;

/// <summary>
/// Reads exactly one HTTP/1.x request from a stream. The header block must arrive completely within
/// <see cref="HttpReaderOptions.HeaderTimeout"/> (one deadline for the whole block, not per read, so a client
/// trickling bytes cannot hold the connection) and the body within <see cref="HttpReaderOptions.BodyTimeout"/>.
/// The terminator is searched incrementally: only newly received bytes (plus three bytes of overlap) are scanned.
/// With a <paramref name="budget"/>, the body buffer is taken from it before it is allocated: a request that does not
/// fit gets 503, and the returned <see cref="HttpReadResult.Lease"/> gives the bytes back when disposed.
/// </summary>
public sealed class HttpRequestReader(Stream stream, HttpReaderOptions options, ByteBudget? budget = null)
{
    /// <summary>
    /// A body up to this size is not taken from the budget (at the connection limit that is 1 MiB in all), so slow, large
    /// bodies cannot keep ordinary requests out.
    /// </summary>
    public const int FreeBodyBytes = 16 * 1024;

    private static ReadOnlySpan<byte> Terminator => "\r\n\r\n"u8;

    public async Task<HttpReadResult> ReadAsync(CancellationToken ct)
    {
        var buffer = new byte[options.MaxHeaderBytes];
        var filled = 0;
        var scanned = 0;
        int headerEnd;

        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(options.HeaderTimeout);
            try
            {
                while (true)
                {
                    if (filled == buffer.Length) return HttpReadResult.Fail(431);

                    var n = await stream.ReadAsync(buffer.AsMemory(filled), deadline.Token).ConfigureAwait(false);
                    if (n == 0) return HttpReadResult.Closed; // EOF (before or in the middle of the header)
                    filled += n;

                    var from = Math.Max(0, scanned - (Terminator.Length - 1));
                    var at = buffer.AsSpan(from, filled - from).IndexOf(Terminator);
                    if (at >= 0)
                    {
                        headerEnd = from + at + Terminator.Length;
                        break;
                    }

                    scanned = filled;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return filled == 0 ? HttpReadResult.Closed : HttpReadResult.Fail(408);
            }
        }

        var parsed = ParseHead(Encoding.Latin1.GetString(buffer, 0, headerEnd - Terminator.Length));
        if (parsed.Error != 0) return HttpReadResult.Fail(parsed.Error);
        var (method, target, headers) = (parsed.Method!, parsed.Target!, parsed.Headers!);

        // ---- framing ----
        if (headers.ContainsKey("transfer-encoding")) return HttpReadResult.Fail(411);

        var length = 0;
        if (headers.TryGetValue("content-length", out var lengthText))
        {
            if (lengthText.Length is 0 or > 18 || !lengthText.All(char.IsAsciiDigit)) return HttpReadResult.Fail(400);
            var value = long.Parse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture);
            if (value > options.MaxBodyBytes) return HttpReadResult.Fail(413);
            length = (int)value;
        }
        else if (method == "POST")
        {
            return HttpReadResult.Fail(411);
        }

        var lease = length > FreeBodyBytes ? budget?.TryRent(length) : null;
        if (lease is { IsRejected: true }) return HttpReadResult.Fail(503);
        try
        {
            var body = lease?.Buffer ?? new byte[length];
            var result = await ReadBodyAsync(method, target, headers, buffer, filled, headerEnd, body, length, ct)
                .ConfigureAwait(false);
            if (result.Request is null) return result; // nothing to hold on to: the finally below returns the bytes
            var held = result with { Lease = lease };
            lease = null;
            return held;
        }
        finally
        {
            lease?.Dispose();
        }
    }

    private async Task<HttpReadResult> ReadBodyAsync(
        string method, string target, Dictionary<string, string> headers, byte[] buffer, int filled, int headerEnd,
        byte[] body, int length, CancellationToken ct)
    {
        var have = Math.Min(filled - headerEnd, length);
        Buffer.BlockCopy(buffer, headerEnd, body, 0, have);

        if (have < length)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(options.BodyTimeout);
            try
            {
                if (headers.TryGetValue("expect", out var expect)
                    && expect.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                {
                    await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), deadline.Token).ConfigureAwait(false);
                    await stream.FlushAsync(deadline.Token).ConfigureAwait(false);
                }

                while (have < length)
                {
                    var n = await stream.ReadAsync(body.AsMemory(have, length - have), deadline.Token).ConfigureAwait(false);
                    if (n == 0) return HttpReadResult.Closed; // the client left mid-body
                    have += n;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return HttpReadResult.Fail(408);
            }
        }

        var path = target;
        var q = target.IndexOf('?');
        if (q >= 0) path = target[..q];
        return new HttpReadResult(new HttpRequest(method, target, path, headers, body.AsMemory(0, length)));
    }

    private readonly record struct Head(int Error, string? Method, string? Target, Dictionary<string, string>? Headers);

    private static Head ParseHead(string text)
    {
        var lines = text.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3 || requestLine[0].Length == 0 || requestLine[1].Length == 0
            || !requestLine[0].All(char.IsAsciiLetterUpper)
            || (requestLine[2] != "HTTP/1.1" && requestLine[2] != "HTTP/1.0"))
            return new Head(400, null, null, null);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var colon = line.IndexOf(':');
            if (colon <= 0 || line[0] is ' ' or '\t') return new Head(400, null, null, null);

            var name = line[..colon];
            if (name.Any(c => c <= ' ' || c >= 127)) return new Head(400, null, null, null);

            name = name.ToLowerInvariant();
            var value = line[(colon + 1)..].Trim(' ', '\t');
            if (headers.TryGetValue(name, out var existing))
            {
                if (name == "content-length") return new Head(400, null, null, null);
                headers[name] = existing + ", " + value;
            }
            else
            {
                headers[name] = value;
            }
        }

        return new Head(0, requestLine[0], requestLine[1], headers);
    }
}
