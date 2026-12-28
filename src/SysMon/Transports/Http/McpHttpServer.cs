using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using SysMon.Hosting;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Push;

namespace SysMon.Transports.Http;

/// <summary>Tunables with the spec's production defaults; tests shrink the time values.</summary>
public sealed record HttpServerOptions
{
    public TimeSpan Keepalive { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan HeaderTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan BodyTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan WriteTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long shutdown waits for SSE streams to write their endings.</summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Enough for a burst: when clients connect faster than the server reads their requests, it must not drop them for new ones.
    /// A connection that has sent nothing costs about 20 KiB, and <see cref="MaxBodyBytesInFlight"/> limits the large bodies.
    /// Not more: with 512, clients that send 1 MB requests without a pause took the service over the 128 MiB of its unit.
    /// </summary>
    public int MaxConnections { get; init; } = 256;

    /// <summary>
    /// What the kernel may keep of a TCP request that was not read yet (it doubles the value for its own data). These buffers
    /// count against the memory limit of the service but not against <see cref="MaxBodyBytesInFlight"/>, and by default each can
    /// grow to several MiB. On a Unix socket the sender pays for them.
    /// </summary>
    public int ReceiveBufferBytes { get; init; } = 32 * 1024;

    /// <summary>At the connection limit: how long a new connection waits for a place before it gets 503.</summary>
    public TimeSpan EvictionWait { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Request body bytes held at once across all connections (8 MiB). A request that would exceed it gets 503 with
    /// Retry-After. Bodies up to <see cref="HttpRequestReader.FreeBodyBytes"/> do not count. Never less than one maximum body (1,000,000 bytes), so a single request always fits.
    /// </summary>
    public long MaxBodyBytesInFlight { get; init; } = 8 * 1024 * 1024;

    /// <summary>
    /// Connections that the kernel keeps until the server accepts them. When it is full, a TCP client tries again only after a
    /// second, which is all the time a hook has, and a hook on a Unix socket fails at once.
    /// </summary>
    public int Backlog { get; init; } = 512;
}

/// <summary>
/// The hand-rolled HTTP/1.1 front end (TCP or Unix socket): one request per connection, Connection: close, plain JSON
/// replies, and close-delimited SSE streams for subscriptions. Check order: path (404), Origin and Host (403),
/// token (401), method.
/// </summary>
public sealed class McpHttpServer(
    ListenAddress address,
    int socketMode,
    string? token,
    McpServer server,
    SubscriberHub hub,
    HealthService health,
    HealthMonitor? monitor,
    Log log,
    HttpServerOptions? options = null,
    IReadOnlyList<string>? allowedHosts = null) : IDisposable
{
    private const string McpPath = "/mcp";

    /// <summary>While waiting for a place: how often to look again for a connection to drop.</summary>
    private static readonly TimeSpan RoomPoll = TimeSpan.FromMilliseconds(10);

    private readonly HttpServerOptions _options = options ?? new HttpServerOptions();
    private readonly string _transportName = address is ListenAddress.Unix ? "unix" : "tcp";
    private readonly HostAllowList _hosts = new(address, allowedHosts);
    private readonly byte[]? _expectedTokenHash =
        token is null ? null : SHA256.HashData(Encoding.UTF8.GetBytes("Bearer " + token));
    private readonly CancellationTokenSource _forceClose = new();
    private readonly ConcurrentDictionary<Task, byte> _tasks = new();
    private readonly ConcurrentDictionary<Socket, byte> _sockets = new();
    private readonly ConcurrentDictionary<Socket, long> _waiting = new(); // connections that may be dropped to make room (no complete request, or refused), by age
    private long _accepted;
    private int _streams; // connections that hold an open SSE stream
    private readonly SemaphoreSlim _rejectSlots = new(16, 16);
    private ByteBudget? _bodyBudget;
    private SemaphoreSlim? _slots;
    private Socket? _listener;
    private bool _createdUnixSocket;

    /// <summary>Request body bytes currently reserved from the budget (tests wait on this instead of racing the server).</summary>
    internal long BodyBytesInFlight => _bodyBudget is { } b ? b.Capacity - b.Available : 0;

    /// <summary>Places taken at the connection limit (tests wait on this too).</summary>
    internal int PlacesInUse => _slots is { } s ? _options.MaxConnections - s.CurrentCount : 0;

    /// <summary>The receive buffer of the listening socket, which every accepted connection inherits (for tests).</summary>
    internal int ListenerReceiveBufferBytes => _listener?.ReceiveBufferSize ?? 0;

    /// <summary>The bound endpoint (useful with port 0). Null before <see cref="Start"/>.</summary>
    public EndPoint? LocalEndPoint => _listener?.LocalEndPoint;

    // ---- binding -------------------------------------------------------------------------------------------

    /// <summary>Binds and listens. Throws if the address cannot be used (e.g. a regular file at the socket path).</summary>
    public void Start()
    {
        _slots = new SemaphoreSlim(_options.MaxConnections, _options.MaxConnections);
        _bodyBudget = new ByteBudget(Math.Max(_options.MaxBodyBytesInFlight, HttpReaderOptions.Default.MaxBodyBytes));
        switch (address)
        {
            case ListenAddress.Tcp tcp:
            {
                var socket = new Socket(tcp.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    // No ReuseAddress: .NET would also set SO_REUSEPORT, and a second server of the same user could then share
                    // the port unnoticed. .NET sets the plain SO_REUSEADDR (a quick restart) by itself.
                    socket.Bind(new IPEndPoint(tcp.Address, tcp.Port));
                    socket.ReceiveBufferSize = _options.ReceiveBufferBytes; // before listen(): accepted connections inherit it
                    socket.Listen(_options.Backlog);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }

                _listener = socket;
                break;
            }
            case ListenAddress.Unix unix:
                StartUnix(unix.Path);
                break;
            default:
                throw new InvalidOperationException("unsupported listen address");
        }
    }

    private void StartUnix(string path)
    {
        switch (UnixFile.GetKind(path))
        {
            case UnixFile.Kind.Other:
                throw new InvalidOperationException($"{path} exists and is not a socket; refusing to delete it");
            case UnixFile.Kind.Socket:
                if (IsLive(path)) throw new InvalidOperationException($"{path} is in use by another process");
                File.Delete(path); // a stale socket left by a previous run
                break;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));
            _createdUnixSocket = true;
            // The mode is set before listen(): connections are refused until then, so there is no window with the
            // default (umask) permissions. The parent directory should be 0750 (RuntimeDirectory) anyway.
            File.SetUnixFileMode(path, (UnixFileMode)socketMode);
            socket.Listen(_options.Backlog);
        }
        catch
        {
            socket.Dispose();
            RemoveUnixSocket(path);
            throw;
        }

        _listener = socket;
    }

    private static bool IsLive(string path)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            probe.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token).AsTask().GetAwaiter().GetResult();
            return true;
        }
        catch (SocketException)
        {
            return false; // refused: nobody is listening
        }
        catch (OperationCanceledException)
        {
            return true; // could not tell; do not steal it
        }
    }

    private void RemoveUnixSocket(string path)
    {
        if (!_createdUnixSocket) return;
        _createdUnixSocket = false;
        try
        {
            if (UnixFile.GetKind(path) == UnixFile.Kind.Socket) File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---- accept loop ---------------------------------------------------------------------------------------

    /// <summary>
    /// Accepts until <paramref name="stop"/> is cancelled, then stops listening, ends all subscriptions, waits up to
    /// <see cref="HttpServerOptions.DrainTimeout"/> for the connections to finish and closes the rest.
    /// </summary>
    public async Task RunAsync(CancellationToken stop)
    {
        var listener = _listener ?? throw new InvalidOperationException("Start() was not called");
        var slots = _slots!;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                Socket client;
                try
                {
                    client = await listener.AcceptAsync(stop).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException e)
                {
                    log.Warn("accept failed", ("error", e.SocketErrorCode.ToString()));
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                // Clients that hold a connection without finishing a request must not lock the others out (the hooks fail
                // open on 503), so the one that has waited longest makes room.
                if (!slots.Wait(0, CancellationToken.None) && !await MakeRoomAsync(slots, stop).ConfigureAwait(false))
                {
                    Track(RejectAsync(client));
                    continue;
                }

                _sockets[client] = 0;
                _waiting[client] = Interlocked.Increment(ref _accepted);
                Track(Task.Run(() => HandleConnectionAsync(client), CancellationToken.None));
            }
        }
        finally
        {
            listener.Dispose();
            hub.CompleteAll(EndReason.Shutdown);
            try
            {
                await Task.WhenAll(_tasks.Keys).WaitAsync(_options.DrainTimeout, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                log.Warn("connections did not finish in time", ("open", _tasks.Count));
            }

            await _forceClose.CancelAsync().ConfigureAwait(false);
            foreach (var s in _sockets.Keys) s.Dispose();
        }
    }

    /// <summary>
    /// At the connection limit: takes the place of the connection that has waited longest, or of one that ends within
    /// <see cref="HttpServerOptions.EvictionWait"/>. A client has its answer a moment before the server gives the place back,
    /// or puts a refused connection on the waiting list, so finding nothing to drop does not mean that all places stay taken.
    /// Streams do stay: when they hold every place, the answer is false at once, so they cannot hold up the accept loop.
    /// </summary>
    private async Task<bool> MakeRoomAsync(SemaphoreSlim slots, CancellationToken stop)
    {
        var started = Stopwatch.GetTimestamp();
        var dropped = false;
        do
        {
            dropped = dropped || DropLongestWaiting();
            if (!dropped && Volatile.Read(ref _streams) >= _options.MaxConnections) return false;
            if (await slots.WaitAsync(RoomPoll, CancellationToken.None).ConfigureAwait(false)) return true;
        }
        while (!stop.IsCancellationRequested && Stopwatch.GetElapsedTime(started) < _options.EvictionWait);

        return false;
    }

    /// <summary>Closes the oldest connection that has no complete request or was refused already; false when there is none.</summary>
    private bool DropLongestWaiting()
    {
        while (LongestWaiting(_waiting) is { } oldest)
        {
            if (!_waiting.TryRemove(oldest, out _)) continue; // its request has just arrived, or it has ended
            log.Debug("connection dropped", ("reason", "limit"));
            oldest.Dispose();
            return true;
        }

        return false;
    }

    /// <summary>
    /// The connection that was accepted first; null when there is none. Not MinBy: it throws on an empty sequence of structs, and
    /// other threads take connections off the list, so it can be empty at any moment.
    /// </summary>
    internal static Socket? LongestWaiting(IEnumerable<KeyValuePair<Socket, long>> waiting)
    {
        Socket? oldest = null;
        var lowest = long.MaxValue;
        foreach (var (socket, number) in waiting)
            if (number < lowest) (oldest, lowest) = (socket, number);
        return oldest;
    }

    private void Track(Task task)
    {
        _tasks[task] = 0;
        _ = task.ContinueWith(t => _tasks.TryRemove(t, out _), TaskScheduler.Default);
    }

    private async Task RejectAsync(Socket client)
    {
        // Only a few rejections may linger at once; beyond that the connection is simply dropped.
        if (!_rejectSlots.Wait(0, CancellationToken.None))
        {
            client.Dispose();
            return;
        }

        try
        {
            using var ns = new NetworkStream(client, ownsSocket: false);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await new HttpResponseWriter(ns, TimeSpan.FromSeconds(1))
                .WriteResponseAsync(503, null, null, cts.Token, "Retry-After: 1").ConfigureAwait(false);
            log.Request(_transportName, null, null, null, RequestLog.Empty, 503, TimeSpan.Zero);
            await LingerAsync(client, ns, _forceClose.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
            _rejectSlots.Release();
        }
    }

    // ---- one connection ------------------------------------------------------------------------------------

    private async Task HandleConnectionAsync(Socket client)
    {
        var ct = _forceClose.Token;
        try
        {
            if (address is ListenAddress.Tcp) client.NoDelay = true;
            using var ns = new NetworkStream(client, ownsSocket: false);
            var started = Stopwatch.GetTimestamp();
            var writer = new HttpResponseWriter(ns, _options.WriteTimeout);
            var read = await new HttpRequestReader(ns, new HttpReaderOptions(_options.HeaderTimeout, _options.BodyTimeout), _bodyBudget)
                .ReadAsync(ct).ConfigureAwait(false);
            if (!_waiting.TryRemove(client, out var age))
            {
                read.Lease?.Dispose();
                return; // dropped to make room
            }

            if (read.Request is { } request)
            {
                using var lease = read.Lease;
                await ServeAsync(ns, writer, request, lease, started, ct).ConfigureAwait(false);
            }
            else if (read.ErrorStatus != 0)
            {
                if (read.ErrorStatus == 503)
                    await writer.WriteResponseAsync(503, null, null, ct, "Retry-After: 1").ConfigureAwait(false);
                else
                    await writer.WriteResponseAsync(read.ErrorStatus, null, null, ct).ConfigureAwait(false);
                log.Request(_transportName, null, null, null, RequestLog.Empty, read.ErrorStatus, Stopwatch.GetElapsedTime(started));
                _waiting[client] = age; // answered: malformed requests must not hold the places either
                await LingerAsync(client, ns, ct).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            log.Debug("connection ended", ("error", e.GetType().Name));
        }
        catch (Exception e)
        {
            log.Error("connection failed", ("error", e.Message));
        }
        finally
        {
            try
            {
                client.Shutdown(SocketShutdown.Send);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
            }

            _waiting.TryRemove(client, out _);
            _sockets.TryRemove(client, out _);
            client.Dispose();
            try
            {
                _slots!.Release();
            }
            catch (ObjectDisposedException)
            {
                // The server was disposed while this connection was winding down.
            }
        }
    }

    /// <summary>
    /// After an early error response the client may still be sending (an oversized body). Closing with unread data
    /// would reset the connection and could destroy the response, so half-close and discard briefly.
    /// </summary>
    private static async Task LingerAsync(Socket client, NetworkStream ns, CancellationToken ct)
    {
        try
        {
            client.Shutdown(SocketShutdown.Send);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(1));
            var sink = new byte[4096];
            var total = 0;
            while (total < 1 << 20)
            {
                var n = await ns.ReadAsync(sink, cts.Token).ConfigureAwait(false);
                if (n == 0) break;
                total += n;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(
        NetworkStream ns, HttpResponseWriter writer, HttpRequest request, BodyLease? lease, long started,
        CancellationToken ct)
    {
        var protocolHeader = request.Header("mcp-protocol-version");

        async Task FinishAsync(int status, RequestLog rl, string? contentType = null, byte[]? body = null)
        {
            await writer.WriteResponseAsync(status, contentType, body, ct).ConfigureAwait(false);
            log.Request(_transportName, request.Method, request.Path, protocolHeader, rl, status, Stopwatch.GetElapsedTime(started));
        }

        if (request.Path != McpPath)
        {
            await FinishAsync(404, RequestLog.Empty).ConfigureAwait(false);
            return;
        }

        // DNS-rebinding protection: CLI agents never send Origin. Browsers do, except on some requests such as same-origin
        // GETs, and there the Host header still names the foreign site.
        if (request.Headers.ContainsKey("origin") || !_hosts.Allows(request.Header("host")))
        {
            await FinishAsync(403, RequestLog.Empty).ConfigureAwait(false);
            return;
        }

        if (!TokenOk(request))
        {
            await FinishAsync(401, RequestLog.Empty).ConfigureAwait(false);
            return;
        }

        switch (request.Method)
        {
            case "POST":
                await ServePostAsync(ns, writer, request, lease, started, protocolHeader, FinishAsync, ct).ConfigureAwait(false);
                break;
            case "GET":
                await ServeGetAsync(ns, writer, request, started, protocolHeader, FinishAsync, ct).ConfigureAwait(false);
                break;
            default:
                await FinishAsync(405, RequestLog.Empty).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Compares the SHA-256 of the presented and the expected header value, so even the length stays hidden.</summary>
    private bool TokenOk(HttpRequest request)
    {
        if (_expectedTokenHash is null) return true;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(request.Header("authorization") ?? ""));
        return CryptographicOperations.FixedTimeEquals(given, _expectedTokenHash);
    }

    private delegate Task Finish(int status, RequestLog rl, string? contentType = null, byte[]? body = null);

    private async Task ServePostAsync(
        NetworkStream ns, HttpResponseWriter writer, HttpRequest request, BodyLease? lease, long started,
        string? protocolHeader, Finish finish, CancellationToken ct)
    {
        if (request.Header("content-type") is { } contentType)
        {
            var semicolon = contentType.IndexOf(';');
            var media = (semicolon < 0 ? contentType : contentType[..semicolon]).Trim();
            if (!media.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                await finish(415, RequestLog.Empty).ConfigureAwait(false);
                return;
            }
        }

        var outcome = server.Handle(request.Body, new McpRequestContext(TransportKind.Http, request.Headers));
        // The outcome holds its own copies (reply body, raw id), so the pooled buffer can go back now: a long-lived
        // listen stream must not keep it.
        lease?.Dispose();
        switch (outcome)
        {
            case Reply reply:
                await finish(reply.HttpStatus, reply.Log, "application/json", reply.Body).ConfigureAwait(false);
                break;
            case Accepted or CancelListen:
                // Over HTTP, closing the stream is the cancellation; a stray cancel notification is a no-op.
                await finish(202, outcome.Log).ConfigureAwait(false);
                break;
            case StartListen listen:
                if (!hub.TryAdd(SubscriptionKind.ModernListen, listen.RawId, out var subscriber))
                {
                    await writer.WriteResponseAsync(503, null, null, ct, "Retry-After: 1").ConfigureAwait(false);
                    log.Request(_transportName, request.Method, request.Path, protocolHeader, listen.Log, 503, Stopwatch.GetElapsedTime(started));
                    break;
                }

                await StreamAsync(ns, writer, subscriber, HttpResponseWriter.SseData(listen.AckMessage), request, started,
                    protocolHeader, listen.Log, ct).ConfigureAwait(false);
                break;
        }
    }

    private async Task ServeGetAsync(
        NetworkStream ns, HttpResponseWriter writer, HttpRequest request, long started, string? protocolHeader,
        Finish finish, CancellationToken ct)
    {
        var rl = RequestLog.Empty with { Era = Era.Legacy };
        if (request.Header("accept") is not { } accept || !accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            await finish(406, rl).ConfigureAwait(false);
            return;
        }

        if (!hub.TryAdd(SubscriptionKind.LegacyStream, null, out var subscriber))
        {
            await writer.WriteResponseAsync(503, null, null, ct, "Retry-After: 1").ConfigureAwait(false);
            log.Request(_transportName, request.Method, request.Path, protocolHeader, rl, 503, Stopwatch.GetElapsedTime(started));
            return;
        }

        // Added to the hub first: a change racing with the snapshot below yields a duplicate event, never a stale one.
        var first = InitialStatus();
        await StreamAsync(ns, writer, subscriber, HttpResponseWriter.SseData(first), request, started, protocolHeader, rl, ct)
            .ConfigureAwait(false);
    }

    private byte[] InitialStatus()
    {
        if (monitor?.Current is { } snapshot)
            return Messages.LegacyStatus(snapshot.Effective,
                HealthReasons.Combine(snapshot.Effective, snapshot.Raw, snapshot.Effective, snapshot.HeldAdvice));
        var report = health.Check();
        return Messages.LegacyStatus(report.Status, report.Reasons);
    }

    // ---- SSE -----------------------------------------------------------------------------------------------

    private async Task StreamAsync(
        NetworkStream ns, HttpResponseWriter writer, Subscriber subscriber, byte[] firstEvent, HttpRequest request,
        long started, string? protocolHeader, RequestLog rl, CancellationToken ct)
    {
        using var watcherStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? watcher = null;
        Interlocked.Increment(ref _streams);
        try
        {
            log.SubscriptionOpened(subscriber.Kind.Wire(), subscriber.Id, _transportName);
            await writer.WriteSseStartAsync(firstEvent, ct).ConfigureAwait(false);
            log.Request(_transportName, request.Method, request.Path, protocolHeader, rl, 200, Stopwatch.GetElapsedTime(started));

            watcher = WatchDisconnectAsync(ns, subscriber, watcherStop.Token);

            while (true)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(_options.Keepalive);
                bool more;
                try
                {
                    more = await subscriber.Reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await writer.WriteAsync(HttpResponseWriter.SseKeepalive, ct).ConfigureAwait(false);
                    continue;
                }

                if (!more) break;

                while (subscriber.Reader.TryRead(out var item))
                {
                    // After a close, a cancel or an overflow nothing more may be written; only a shutdown drains.
                    if (subscriber.EndedBecause is { } ended && ended != EndReason.Shutdown) return;
                    if (item is not PushMessage m) continue;
                    await writer.WriteAsync(HttpResponseWriter.SseData(m.Json), ct).ConfigureAwait(false);
                    log.Push(m.Kind, subscriber.Id, m.Status);
                }
            }

            if (subscriber.EndedBecause == EndReason.Shutdown && subscriber.Kind == SubscriptionKind.ModernListen)
                await writer.WriteAsync(HttpResponseWriter.SseData(Messages.ListenComplete(subscriber.RawId!)), ct)
                    .ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // A write error or timeout: the client is gone or stuck.
        }
        finally
        {
            hub.Remove(subscriber, EndReason.ClientClosed); // a no-op when it already ended for another reason
            await watcherStop.CancelAsync().ConfigureAwait(false);
            if (watcher is not null) await watcher.ConfigureAwait(false);
            Interlocked.Decrement(ref _streams);
        }
    }

    /// <summary>
    /// Keeps one 1-byte read pending on the socket: end of stream or an error means the client disconnected, which
    /// removes the subscription (and thereby wakes the writer loop).
    /// </summary>
    private async Task WatchDisconnectAsync(NetworkStream ns, Subscriber subscriber, CancellationToken ct)
    {
        var buffer = new byte[1];
        try
        {
            while (await ns.ReadAsync(buffer, ct).ConfigureAwait(false) > 0)
            {
                // Stray bytes from a client after its request are ignored.
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }

        hub.Remove(subscriber, EndReason.ClientClosed);
    }

    // ---- shutdown ------------------------------------------------------------------------------------------

    /// <summary>Closes the listener and removes the Unix socket file (only if this instance created it).</summary>
    public void Dispose()
    {
        _listener?.Dispose();
        if (address is ListenAddress.Unix unix) RemoveUnixSocket(unix.Path);
        _forceClose.Dispose();
        _slots?.Dispose();
        _rejectSlots.Dispose();
    }
}
