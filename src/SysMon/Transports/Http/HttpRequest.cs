namespace SysMon.Transports.Http;

/// <param name="Method">As sent (case-sensitive).</param>
/// <param name="Target">The request target including any query.</param>
/// <param name="Path">The target without its query.</param>
/// <param name="Headers">Lowercase names; repeated headers are joined with ", " (Content-Length may not repeat).</param>
/// <param name="Body">Exactly Content-Length bytes. With a pooled buffer it is valid only until the read result's
/// lease is disposed.</param>
public sealed record HttpRequest(
    string Method, string Target, string Path, IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Body)
{
    public string? Header(string lowercaseName) => Headers.TryGetValue(lowercaseName, out var v) ? v : null;
}

/// <summary>
/// Either a request, a protocol error to answer with <see cref="ErrorStatus"/>, or (both null/0) a connection that
/// closed before sending anything. <see cref="Lease"/> holds the request's body bytes in the server's
/// <see cref="ByteBudget"/>; the caller disposes it when the body is no longer needed.
/// </summary>
public sealed record HttpReadResult(HttpRequest? Request, int ErrorStatus = 0, BodyLease? Lease = null)
{
    public static HttpReadResult Closed { get; } = new((HttpRequest?)null);

    public static HttpReadResult Fail(int status) => new((HttpRequest?)null, status);
}

/// <param name="MaxBodyBytes">
/// Far more than a normal request needs (a few KB). Not more: handling a request takes a multiple of its size, and the .NET
/// runtime does not see the memory limit of the systemd unit, so with 1 MB a few clients could get the service killed.
/// </param>
public sealed record HttpReaderOptions(
    TimeSpan HeaderTimeout,
    TimeSpan BodyTimeout,
    int MaxHeaderBytes = 16 * 1024,
    int MaxBodyBytes = 64 * 1024)
{
    public static HttpReaderOptions Default { get; } = new(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
}
