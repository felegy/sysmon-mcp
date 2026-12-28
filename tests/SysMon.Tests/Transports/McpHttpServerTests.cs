using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysMon.Hosting;
using SysMon.Push;
using SysMon.Tests.Protocol;
using SysMon.Transports.Http;

namespace SysMon.Tests.Transports;

internal sealed record RawResponse(int Status, Dictionary<string, string> Headers, string Body, string Raw);

/// <summary>A minimal raw-socket HTTP client (TCP or Unix) so the server sees exactly the bytes the test sends.</summary>
internal sealed class RawClient : IDisposable
{
    private readonly Socket _socket;
    private readonly StringBuilder _received = new();
    private readonly byte[] _buffer = new byte[8192];

    private RawClient(Socket socket) => _socket = socket;

    public static async Task<RawClient> ConnectAsync(EndPoint endpoint)
    {
        var family = endpoint is UnixDomainSocketEndPoint ? AddressFamily.Unix : endpoint.AddressFamily;
        var socket = new Socket(family, SocketType.Stream, family == AddressFamily.Unix ? ProtocolType.Unspecified : ProtocolType.Tcp);
        await socket.ConnectAsync(endpoint, TestContext.Current.CancellationToken);
        return new RawClient(socket);
    }

    public string Received => _received.ToString();

    public async Task SendAsync(string text) =>
        await _socket.SendAsync(Encoding.UTF8.GetBytes(text), TestContext.Current.CancellationToken);

    public static string Request(string method, string path, string? body = null, params string[] headers)
    {
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\nHost: localhost\r\n");
        foreach (var h in headers) sb.Append(h).Append("\r\n");
        if (body is not null) sb.Append("Content-Length: ").Append(Encoding.UTF8.GetByteCount(body)).Append("\r\n");
        sb.Append("\r\n").Append(body);
        return sb.ToString();
    }

    /// <summary>Reads until the peer closes (a Connection: close response) and parses it.</summary>
    public async Task<RawResponse> ReadResponseAsync()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var n = await _socket.ReceiveAsync(_buffer, cts.Token);
            if (n == 0) break;
            _received.Append(Encoding.UTF8.GetString(_buffer, 0, n));
        }

        return Parse(_received.ToString());
    }

    /// <summary>Reads until the received text contains <paramref name="marker"/>; fails the test after 5 s.</summary>
    public async Task<string> ReadUntilAsync(string marker)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        while (!_received.ToString().Contains(marker, StringComparison.Ordinal))
        {
            var n = await _socket.ReceiveAsync(_buffer, cts.Token);
            if (n == 0) Assert.Fail($"connection closed before '{marker}'; received: {_received}");
            _received.Append(Encoding.UTF8.GetString(_buffer, 0, n));
        }

        return _received.ToString();
    }

    /// <summary>The data: payloads received so far, parsed.</summary>
    public List<JsonDocument> Events() => [.. BodyText().Split("\n\n")
        .Select(e => e.Trim()).Where(e => e.StartsWith("data: ", StringComparison.Ordinal))
        .Select(e => JsonDocument.Parse(e["data: ".Length..]))];

    private string BodyText()
    {
        var text = _received.ToString();
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return split < 0 ? "" : text[(split + 4)..];
    }

    public async Task<JsonDocument> NextEventAsync(int index)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Events().Count <= index)
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"no event #{index}; received: {_received}");
            await ReadMoreAsync();
        }

        return Events()[index];
    }

    private async Task ReadMoreAsync()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        var n = await _socket.ReceiveAsync(_buffer, cts.Token);
        if (n == 0) Assert.Fail($"connection closed; received: {_received}");
        _received.Append(Encoding.UTF8.GetString(_buffer, 0, n));
    }

    /// <summary>True when the peer has closed the connection (reads until EOF within the timeout).</summary>
    public async Task<bool> ReachesEofAsync(TimeSpan timeout)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(timeout);
        try
        {
            while (true)
            {
                var n = await _socket.ReceiveAsync(_buffer, cts.Token);
                if (n == 0) return true;
                _received.Append(Encoding.UTF8.GetString(_buffer, 0, n));
            }
        }
        catch (OperationCanceledException) when (!TestContext.Current.CancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    public static RawResponse Parse(string raw)
    {
        var split = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = split < 0 ? raw : raw[..split];
        var body = split < 0 ? "" : raw[(split + 4)..];
        var lines = head.Split("\r\n");
        var status = int.Parse(lines[0].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var c = line.IndexOf(':');
            headers[line[..c]] = line[(c + 1)..].Trim();
        }

        return new RawResponse(status, headers, body, raw);
    }

    public void Dispose() => _socket.Dispose();
}

internal sealed class HttpHarness : IAsyncDisposable
{
    private readonly string? _dir;
    private readonly CancellationTokenSource _stop = new();
    private readonly TextWriter _logSync;
    private readonly HeldLog _heldLog;

    private HttpHarness(TestRig rig, bool unix, string? token, HttpServerOptions? options, int socketMode)
    {
        Rig = rig;
        LogOut = _heldLog = new HeldLog();
        // Server threads write through a synchronized wrapper (it locks on itself), so LogText reads under the same lock.
        _logSync = TextWriter.Synchronized(LogOut);
        Log = new Log(_logSync, LogLevel.Debug);
        Hub = new SubscriberHub(Log);
        if (rig.Monitor is { } monitor) monitor.Changed += Hub.OnChanged;

        ListenAddress address;
        if (unix)
        {
            _dir = Path.Combine(Path.GetTempPath(), "sysmon-t-" + Guid.NewGuid().ToString("N")[..10]);
            Directory.CreateDirectory(_dir);
            SocketPath = Path.Combine(_dir, "s.sock");
            address = new ListenAddress.Unix(SocketPath);
        }
        else
        {
            address = new ListenAddress.Tcp(IPAddress.Loopback, 0);
        }

        Server = new McpHttpServer(address, socketMode, token, rig.Server, Hub, rig.Health, rig.Monitor, Log, options);
    }

    public TestRig Rig { get; }

    public StringWriter LogOut { get; }

    /// <summary>The log so far, read under the writer lock.</summary>
    public string LogText()
    {
        lock (_logSync) return LogOut.ToString();
    }

    /// <summary>Waits (up to 5 s) until <paramref name="text"/> occurs at least <paramref name="count"/> times in the log.</summary>
    public async Task WaitForLogCountAsync(string text, int count)
    {
        for (var i = 0; i < 500 && Occurrences(LogText(), text) < count; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.True(Occurrences(LogText(), text) >= count, $"expected {count} x '{text}' in the log");
    }

    private static int Occurrences(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    /// <summary>
    /// Waits (up to 5 s) for a log line. The server may write it after the response or event the test waited for,
    /// e.g. it removes a subscriber before it logs the close.
    /// </summary>
    public async Task WaitForLogAsync(string text)
    {
        for (var i = 0; i < 500 && !LogText().Contains(text, StringComparison.Ordinal); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Contains(text, LogText());
    }

    /// <summary>
    /// Makes every log write wait until the result is disposed. A connection logs its request after the answer and before it
    /// gives its place back, so this holds it exactly there.
    /// </summary>
    public IDisposable HoldLog() => new LogHold(_logSync);

    /// <summary>
    /// Makes the log wait in front of a line with <paramref name="text"/> until the result is disposed. A dropped connection logs
    /// "connection ended" before it gives its place back.
    /// </summary>
    public IDisposable HoldLogAt(string text) => _heldLog.HoldAt(text);

    private sealed class HeldLog : StringWriter
    {
        private volatile Hold? _hold;

        public IDisposable HoldAt(string text) => _hold = new Hold(text);

        public override void Write(string? value)
        {
            if (_hold is { } hold && value!.Contains(hold.Text, StringComparison.Ordinal)) hold.Released.Wait();
            base.Write(value);
        }

        private sealed class Hold(string text) : IDisposable
        {
            public string Text => text;

            public ManualResetEventSlim Released { get; } = new();

            public void Dispose() => Released.Set();
        }
    }

    private sealed class LogHold : IDisposable
    {
        private readonly ManualResetEventSlim _release = new();
        private readonly Thread _thread;

        public LogHold(object gate)
        {
            // A thread of its own: a lock belongs to a thread, and an async test changes threads.
            using var held = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                lock (gate)
                {
                    held.Set();
                    _release.Wait();
                }
            }) { IsBackground = true };
            _thread.Start();
            held.Wait();
        }

        public void Dispose()
        {
            _release.Set();
            _thread.Join();
        }
    }

    public Log Log { get; }

    public SubscriberHub Hub { get; }

    public McpHttpServer Server { get; }

    public string? SocketPath { get; }

    public Task? Run { get; private set; }

    public EndPoint Endpoint => SocketPath is not null ? new UnixDomainSocketEndPoint(SocketPath) : Server.LocalEndPoint!;

    /// <param name="accept">False: the server listens, so clients can connect, but it accepts nobody before <see cref="Accept"/>.</param>
    public static HttpHarness Start(
        bool unix, TestRig? rig = null, string? token = null, HttpServerOptions? options = null,
        int socketMode = 0x1B0 /* 0660 */, bool accept = true)
    {
        var h = new HttpHarness(rig ?? new TestRig(calmRoot: true), unix, token, options, socketMode);
        h.Server.Start();
        if (accept) h.Accept();
        return h;
    }

    public void Accept() => Run = Server.RunAsync(_stop.Token);

    public Task<RawClient> ConnectAsync() => RawClient.ConnectAsync(Endpoint);

    public async Task<RawResponse> SendAsync(string method, string path, string? body = null, params string[] headers)
    {
        using var c = await ConnectAsync();
        await c.SendAsync(RawClient.Request(method, path, body, headers));
        return await c.ReadResponseAsync();
    }

    /// <summary>Waits (up to 30 s) until the server holds exactly <paramref name="bytes"/> of request bodies.</summary>
    public async Task WaitForBodyBytesInFlightAsync(long bytes)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Server.BodyBytesInFlight != bytes)
        {
            Assert.True(DateTime.UtcNow < until, $"body bytes in flight stayed {Server.BodyBytesInFlight}, expected {bytes}");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Waits (up to 30 s) until no connection holds a place.</summary>
    public async Task WaitForNoConnectionsAsync()
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Server.PlacesInUse != 0)
        {
            Assert.True(DateTime.UtcNow < until, $"{Server.PlacesInUse} connections still hold a place");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (Run is not null) await Run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (Run is not null)
        {
            try
            {
                await Run.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (TimeoutException)
            {
            }
        }

        Server.Dispose();
        Rig.Dispose();
        _stop.Dispose();
        if (_dir is not null && Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    // ---- request helpers ----

    public static string[] Modern(string method, params string[] more) =>
        ["Content-Type: application/json", "MCP-Protocol-Version: " + TestRig.M, "Mcp-Method: " + method, .. more];

    public static string Json(RawResponse r) => r.Body;
}

public class McpHttpServerTests
{
    public static TheoryData<bool> Transports => new() { false, true };

    private static HttpServerOptions Fast => new()
    {
        Keepalive = TimeSpan.FromMilliseconds(150),
        HeaderTimeout = TimeSpan.FromMilliseconds(300),
        BodyTimeout = TimeSpan.FromMilliseconds(300),
        WriteTimeout = TimeSpan.FromSeconds(1),
        DrainTimeout = TimeSpan.FromSeconds(1),
    };

    // For every test that expects success: a loaded runner can stall a request far past 300 ms, and the server then
    // correctly answers 408 or cuts the stream. Generous deadlines cost nothing when the server answers at once.
    // The keepalive stays short (the keepalive test needs it; an early comment is harmless elsewhere).
    private static HttpServerOptions Patient => Fast with
    {
        HeaderTimeout = TimeSpan.FromSeconds(30),
        BodyTimeout = TimeSpan.FromSeconds(30),
        WriteTimeout = TimeSpan.FromSeconds(10),
        DrainTimeout = TimeSpan.FromSeconds(10),
        EvictionWait = TimeSpan.FromSeconds(30),
    };
    private static readonly string Discover = TestRig.ModernBody("server/discover");

    private static string ListenBody(string id = "1") =>
        TestRig.ModernBody("subscriptions/listen", "\"notifications\":{\"resourceSubscriptions\":[\"sysmon://health\"]},", id);

    // ---- plain request/response ----

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Post_modern_discover(bool unix)
    {
        await using var h = HttpHarness.Start(unix, options: Patient);
        var r = await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"));
        Assert.Equal(200, r.Status);
        Assert.Equal("application/json", r.Headers["Content-Type"]);
        Assert.Equal("close", r.Headers["Connection"]);
        using var doc = JsonDocument.Parse(r.Body);
        Assert.Equal("complete", doc.RootElement.GetProperty("result").GetProperty("resultType").GetString());
        Assert.Equal(r.Body.Length, int.Parse(r.Headers["Content-Length"], System.Globalization.CultureInfo.InvariantCulture));
        await h.WaitForLogAsync($"transport={(unix ? "unix" : "tcp")} http_method=POST path=/mcp mcp_protocol_version={TestRig.M} rpc_method=server/discover");
        await h.WaitForLogAsync("status=200");
    }

    [Fact]
    public async Task Query_string_is_ignored_for_routing()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var r = await h.SendAsync("POST", "/mcp?x=1", Discover, HttpHarness.Modern("server/discover"));
        Assert.Equal(200, r.Status);
    }

    [Fact]
    public async Task Modern_header_mismatch_is_400_with_the_jsonrpc_error()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var r = await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("tools/list"));
        Assert.Equal(400, r.Status);
        using var doc = JsonDocument.Parse(r.Body);
        Assert.Equal(-32020, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Legacy_initialize_over_http()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var body = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}";
        var r = await h.SendAsync("POST", "/mcp", body, "Content-Type: application/json");
        Assert.Equal(200, r.Status);
        Assert.False(r.Headers.ContainsKey("Mcp-Session-Id"));
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Wrong_path_is_404(bool unix)
    {
        await using var h = HttpHarness.Start(unix, options: Patient);
        Assert.Equal(404, (await h.SendAsync("POST", "/other", Discover, HttpHarness.Modern("server/discover"))).Status);
        Assert.Equal(404, (await h.SendAsync("GET", "/")).Status);
        Assert.Equal(404, (await h.SendAsync("POST", "/mcp/", Discover, HttpHarness.Modern("server/discover"))).Status);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Origin_header_is_403(bool unix)
    {
        await using var h = HttpHarness.Start(unix, options: Patient);
        var r = await h.SendAsync("POST", "/mcp", Discover,
            [.. HttpHarness.Modern("server/discover"), "Origin: http://evil.example"]);
        Assert.Equal(403, r.Status);
        await h.WaitForLogAsync("status=403"); // the request line is written after the response
        Assert.DoesNotContain("evil.example", h.LogText()); // only present/absent matters
    }

    [Theory]
    [InlineData("Host: evil.example:8765\r\n", 403)]
    [InlineData("", 403)]
    [InlineData("Host: localhost\r\nHost: evil.example\r\n", 403)]
    [InlineData("Host: 127.0.0.1:8765\r\n", 200)]
    public async Task Host_header_is_checked_on_tcp_before_the_legacy_stream_opens(string hostLines, int status)
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        using var c = await h.ConnectAsync();
        await c.SendAsync($"GET /mcp HTTP/1.1\r\n{hostLines}Accept: text/event-stream\r\n\r\n");
        Assert.StartsWith($"HTTP/1.1 {status} ", await c.ReadUntilAsync("\r\n\r\n"));
        if (status == 403) await h.WaitForLogAsync("status=403");
        Assert.DoesNotContain("evil.example", h.LogText());
    }

    [Theory]
    [InlineData("Host: anything\r\n")]
    [InlineData("")]
    public async Task Host_header_is_not_checked_on_a_unix_socket(string hostLines)
    {
        await using var h = HttpHarness.Start(true, options: Patient);
        using var c = await h.ConnectAsync();
        await c.SendAsync($"GET /mcp HTTP/1.1\r\n{hostLines}Accept: text/event-stream\r\n\r\n");
        Assert.StartsWith("HTTP/1.1 200 ", await c.ReadUntilAsync("\r\n\r\n"));
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Token_is_enforced(bool unix)
    {
        const string token = "s3cr3t-token-value";
        await using var h = HttpHarness.Start(unix, token: token, options: Patient);
        var modern = HttpHarness.Modern("server/discover");

        var missing = await h.SendAsync("POST", "/mcp", Discover, modern);
        Assert.Equal(401, missing.Status);
        Assert.Equal("Bearer", missing.Headers["WWW-Authenticate"]);

        Assert.Equal(401, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: Bearer wrong"])).Status);
        Assert.Equal(401, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: Bearer " + token + "x"])).Status);
        Assert.Equal(401, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: Bearer " + token[..^1]])).Status);
        Assert.Equal(401, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: " + token])).Status);
        Assert.Equal(401, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: bearer " + token])).Status);
        Assert.Equal(200, (await h.SendAsync("POST", "/mcp", Discover, [.. modern, "Authorization: Bearer " + token])).Status);

        await h.WaitForLogCountAsync("msg=request", 7); // one line per request above, written after each response
        var log = h.LogText();
        Assert.DoesNotContain(token, log);
        Assert.DoesNotContain("Bearer", log);
        Assert.DoesNotContain("wrong", log);
    }

    [Fact]
    public async Task Check_order_is_path_then_origin_then_token_then_method()
    {
        await using var h = HttpHarness.Start(false, token: "t", options: Patient);
        Assert.Equal(404, (await h.SendAsync("DELETE", "/nope", null, "Origin: x")).Status);
        Assert.Equal(403, (await h.SendAsync("DELETE", "/mcp", null, "Origin: x")).Status);
        Assert.Equal(401, (await h.SendAsync("DELETE", "/mcp")).Status);
        var r = await h.SendAsync("DELETE", "/mcp", null, "Authorization: Bearer t");
        Assert.Equal(405, r.Status);
        Assert.Equal("GET, POST", r.Headers["Allow"]);
    }

    [Theory]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("OPTIONS")]
    [InlineData("HEAD")]
    public async Task Other_methods_are_405(string method)
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var r = await h.SendAsync(method, "/mcp");
        Assert.Equal(405, r.Status);
        Assert.Equal("GET, POST", r.Headers["Allow"]);
    }

    [Fact]
    public async Task Wrong_content_type_is_415_and_parameters_are_allowed()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var plain = await h.SendAsync("POST", "/mcp", Discover, "Content-Type: text/plain", "MCP-Protocol-Version: " + TestRig.M, "Mcp-Method: server/discover");
        Assert.Equal(415, plain.Status);
        var charset = await h.SendAsync("POST", "/mcp", Discover, "Content-Type: Application/JSON; charset=utf-8",
            "MCP-Protocol-Version: " + TestRig.M, "Mcp-Method: server/discover");
        Assert.Equal(200, charset.Status);
    }

    [Fact]
    public async Task Notification_is_202_with_an_empty_body()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var r = await h.SendAsync("POST", "/mcp", "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}",
            "Content-Type: application/json");
        Assert.Equal(202, r.Status);
        Assert.Equal("", r.Body);
        Assert.Equal("0", r.Headers["Content-Length"]);
    }

    [Fact]
    public async Task Cancel_notification_over_http_is_202()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var r = await h.SendAsync("POST", "/mcp", "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":1}}",
            "Content-Type: application/json");
        Assert.Equal(202, r.Status);
    }

    [Fact]
    public async Task Too_large_and_chunked_and_missing_length()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        using (var c = await h.ConnectAsync())
        {
            await c.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\nContent-Length: 2000000\r\n\r\n");
            Assert.Equal(413, (await c.ReadResponseAsync()).Status);
        }

        using (var c = await h.ConnectAsync())
        {
            await c.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
            Assert.Equal(411, (await c.ReadResponseAsync()).Status);
        }

        using (var c = await h.ConnectAsync())
        {
            await c.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\n\r\n");
            Assert.Equal(411, (await c.ReadResponseAsync()).Status);
        }

        var big = await h.SendAsync("POST", "/mcp", null, "X-Big: " + new string('a', 17_000));
        Assert.Equal(431, big.Status);
    }

    [Fact]
    public async Task Garbage_is_400_and_the_server_keeps_serving()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        using (var c = await h.ConnectAsync())
        {
            await c.SendAsync("\u0001\u0002 nonsense\r\n\r\n");
            Assert.Equal(400, (await c.ReadResponseAsync()).Status);
        }

        Assert.Equal(200, (await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"))).Status);
    }

    [Fact]
    public async Task Expect_100_continue_works_end_to_end()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        using var c = await h.ConnectAsync();
        var head = RawClient.Request("POST", "/mcp", Discover, [.. HttpHarness.Modern("server/discover"), "Expect: 100-continue"]);
        var split = head.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        await c.SendAsync(head[..split]);
        await c.ReadUntilAsync("100 Continue\r\n\r\n");
        await c.SendAsync(head[split..]);
        var r = await c.ReadResponseAsync();
        Assert.Contains("200 OK", r.Raw);
    }

    // ---- slowloris and limits ----

    [Fact]
    public async Task Slow_header_is_cut_off_by_the_overall_deadline()
    {
        await using var h = HttpHarness.Start(false, options: Fast);
        using var c = await h.ConnectAsync();
        await c.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\n");
        var r = await c.ReadResponseAsync();
        Assert.Equal(408, r.Status);
    }

    [Fact]
    public async Task Silent_connection_is_closed_quietly()
    {
        await using var h = HttpHarness.Start(false, options: Fast);
        using var c = await h.ConnectAsync();
        Assert.True(await c.ReachesEofAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("", c.Received);
    }

    [Fact]
    public async Task Idle_connections_at_the_limit_make_room_for_requests()
    {
        var options = Patient with { MaxConnections = 2, HeaderTimeout = TimeSpan.FromSeconds(30) };
        await using var h = HttpHarness.Start(false, options: options);
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        await a.SendAsync("POST /mcp HTTP/1.1\r\n");
        for (var i = 0; i < 5; i++)
            Assert.Equal(200, (await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"))).Status);
        await h.WaitForLogAsync("msg=\"connection dropped\"");
    }

    [Fact]
    public async Task Refused_connections_kept_open_make_room_for_requests()
    {
        await using var h = HttpHarness.Start(false, options: Patient with { MaxConnections = 2 });
        for (var i = 0; i < 5; i++)
        {
            // Connections of the round before that still hold a place would make the server drop a or b before they are refused.
            await h.WaitForNoConnectionsAsync();
            using var a = await h.ConnectAsync();
            using var b = await h.ConnectAsync();
            foreach (var c in new[] { a, b })
            {
                await c.SendAsync("BAD\r\n\r\n");
                await c.ReadUntilAsync("400");
            }

            Assert.Equal(200, (await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"))).Status);
        }

        await h.WaitForLogAsync("msg=\"connection dropped\"");
    }

    [Fact]
    public async Task Answered_connections_that_are_still_closing_make_room_for_requests()
    {
        await using var h = HttpHarness.Start(false, options: Patient with { MaxConnections = 2 });
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        Task<RawResponse> third;
        using (h.HoldLog())
        {
            foreach (var c in new[] { a, b }) await AskAsync(c, "200 OK");
            third = h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"));
            await Task.Delay(100, TestContext.Current.CancellationToken); // the accept loop finds no place and nothing to drop
        }

        Assert.Equal(200, (await third).Status);
    }

    [Fact]
    public async Task Connections_refused_a_moment_ago_make_room_for_requests()
    {
        await using var h = HttpHarness.Start(false, options: Patient with { MaxConnections = 2 });
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        Task<RawResponse> third;
        using (h.HoldLog())
        {
            foreach (var c in new[] { a, b })
            {
                await c.SendAsync("BAD\r\n\r\n");
                await c.ReadUntilAsync("400");
            }

            third = h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"));
            await Task.Delay(100, TestContext.Current.CancellationToken); // refused, but not yet on the list of those to drop
        }

        Assert.Equal(200, (await third).Status);
        await h.WaitForLogAsync("msg=\"connection dropped\"");
    }

    [Fact]
    public async Task A_request_gets_503_when_no_place_becomes_free_in_time()
    {
        var options = Patient with { MaxConnections = 2, EvictionWait = TimeSpan.FromMilliseconds(50) };
        await using var h = HttpHarness.Start(false, options: options);
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        using (h.HoldLog())
        {
            foreach (var c in new[] { a, b }) await AskAsync(c, "200 OK");
            using var third = await h.ConnectAsync();
            await AskAsync(third, "503 Service Unavailable");
        }
    }

    [Fact]
    public async Task Waiting_for_a_place_ends_at_shutdown()
    {
        var options = Patient with { MaxConnections = 2, EvictionWait = TimeSpan.FromMinutes(5) };
        await using var h = HttpHarness.Start(false, options: options);
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        Task stopped;
        using (h.HoldLog())
        {
            foreach (var c in new[] { a, b }) await AskAsync(c, "200 OK");
            using var third = await h.ConnectAsync();
            var refused = AskAsync(third, "503 Service Unavailable");
            await Task.Delay(100, TestContext.Current.CancellationToken);
            Assert.False(refused.IsCompleted);
            stopped = h.StopAsync();
            await refused;
        }

        await stopped;
    }

    /// <summary>Sends a request and waits for the start of the answer, not for the end of the connection.</summary>
    private static async Task AskAsync(RawClient c, string status)
    {
        await c.SendAsync(RawClient.Request("POST", "/mcp", Discover, HttpHarness.Modern("server/discover")));
        await c.ReadUntilAsync(status);
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task A_burst_of_clients_that_connect_first_and_ask_later_is_answered(bool unix)
    {
        await using var h = HttpHarness.Start(unix, options: Patient, accept: false);
        var clients = new List<RawClient>();
        try
        {
            // All of them fit into the queue of the kernel, and then all of them can be connected without a request.
            for (var i = 0; i < 200; i++)
                clients.Add(await h.ConnectAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            h.Accept();
            foreach (var c in clients) await c.SendAsync(RawClient.Request("POST", "/mcp", Discover, HttpHarness.Modern("server/discover")));
            foreach (var c in clients) Assert.Equal(200, (await c.ReadResponseAsync()).Status);
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
        }
    }

    [Fact]
    public async Task The_kernel_keeps_little_of_a_request_that_was_not_read_yet()
    {
        // The buffers count against the memory limit of the service: 256 connections x 64 KiB (Linux doubles the value) = 16 MiB.
        await using var h = HttpHarness.Start(false);
        Assert.InRange(h.Server.ListenerReceiveBufferBytes, 1, 64 * 1024);
        Assert.Equal(256, new HttpServerOptions().MaxConnections);
    }

    [Fact]
    public async Task A_new_connection_takes_the_place_of_one_other_only()
    {
        await using var h = HttpHarness.Start(false, options: Patient with { MaxConnections = 3 });
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        using var c = await h.ConnectAsync();
        Task<RawResponse> fourth;
        using (h.HoldLogAt("connection ended"))
        {
            fourth = h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"));
            await Task.Delay(100, TestContext.Current.CancellationToken); // the place is not free yet, and the accept loop looks again and again
        }

        Assert.Equal(200, (await fourth).Status);
        await AskAsync(b, "200 OK"); // only the oldest one had to go
        await AskAsync(c, "200 OK");
    }

    [Fact]
    public void The_longest_waiting_connection_is_none_when_all_have_left()
    {
        using var first = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var second = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        Assert.Same(first, McpHttpServer.LongestWaiting([new(second, 2), new(first, 1)]));

        // At the connection limit the last waiting connection can leave the list just before it is searched.
        Assert.Null(McpHttpServer.LongestWaiting([]));
    }

    [Fact]
    public async Task A_second_server_cannot_share_the_port()
    {
        await using var first = HttpHarness.Start(false);
        using var second = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        second.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
        var e = Assert.Throws<System.Net.Sockets.SocketException>(() => second.Bind(first.Server.LocalEndPoint!));
        Assert.Equal(System.Net.Sockets.SocketError.AddressAlreadyInUse, e.SocketErrorCode);
    }

    [Fact]
    public async Task Connection_limit_answers_503_with_retry_after()
    {
        // Two open streams: they have sent their request, so they are not dropped to make room. They would stay for longer than
        // the test, so the server must not wait for one of them to end either.
        var options = Patient with { MaxConnections = 2, EvictionWait = TimeSpan.FromMinutes(5) };
        await using var h = HttpHarness.Start(false, options: options);
        using var a = await h.ConnectAsync();
        using var b = await h.ConnectAsync();
        foreach (var c in new[] { a, b }) await c.SendAsync("GET /mcp HTTP/1.1\r\nHost: localhost\r\nAccept: text/event-stream\r\n\r\n");

        foreach (var c in new[] { a, b }) await c.ReadUntilAsync("data:");
        var r = await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"));
        Assert.Equal(503, r.Status);
        Assert.Equal("1", r.Headers["Retry-After"]);
    }

    [Fact]
    public async Task Body_budget_answers_503_while_bodies_are_held_and_recovers()
    {
        // Budget = one maximum body: a connection that announces 1,000,000 bytes and sends nothing holds all of it.
        var options = Patient with { MaxBodyBytesInFlight = 1_000_000, BodyTimeout = TimeSpan.FromSeconds(30) };
        await using var h = HttpHarness.Start(false, options: options);
        using (var holder = await h.ConnectAsync())
        {
            await holder.SendAsync("POST /mcp HTTP/1.1\r\nHost: x\r\nContent-Type: application/json\r\nContent-Length: 1000000\r\n\r\n{");

            // Wait until the server has reserved the holder's body, with no other request in flight: a poll sent earlier
            // could take its few bytes first, and the holder's 1,000,000 would then be the request that is rejected.
            await h.WaitForBodyBytesInFlightAsync(1_000_000);
            var r = await h.SendAsync("POST", "/mcp", Pad(Discover, 20_000), HttpHarness.Modern("server/discover"));
            Assert.Equal(503, r.Status);
            Assert.Equal("1", r.Headers["Retry-After"]);
            // A small body, like that of a hook, does not count and is served meanwhile.
            Assert.Equal(200, (await h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"))).Status);
        }

        // The holder left mid-body: its bytes are returned and requests are served again.
        await h.WaitForBodyBytesInFlightAsync(0);
        var ok = await h.SendAsync("POST", "/mcp", Pad(Discover, 20_000), HttpHarness.Modern("server/discover"));
        Assert.Equal(200, ok.Status);
    }

    private static string Pad(string body, int length) =>
        body.Replace("\"params\":{", "\"params\":{\"pad\":\"" + new string('x', length - body.Length) + "\",");

    [Fact]
    public async Task Listen_stream_does_not_keep_its_body_reserved()
    {
        var body = Pad(ListenBody(), 20_000);
        var options = Patient with { MaxBodyBytesInFlight = 1_000_000 };
        await using var h = HttpHarness.Start(false, options: options);
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("POST", "/mcp", body, HttpHarness.Modern("subscriptions/listen")));
        await c.ReadUntilAsync("acknowledged");

        // With the listen's bytes still reserved this would not fit (budget 1,000,000 = one maximum body).
        var big = Pad(Discover, 999_000);
        Assert.InRange(big.Length, 990_000, 1_000_000);
        var r = await h.SendAsync("POST", "/mcp", big, HttpHarness.Modern("server/discover"));
        Assert.Equal(200, r.Status);
    }

    // ---- SSE: modern listen ----

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Listen_streams_ack_push_and_completion(bool unix)
    {
        var rig = new TestRig(monitorScript: TestRig.CritThenOk());
        await using var h = HttpHarness.Start(unix, rig, options: Patient with { Keepalive = TimeSpan.FromSeconds(30) });
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("POST", "/mcp", ListenBody("7"), HttpHarness.Modern("subscriptions/listen")));

        using var ack = await c.NextEventAsync(0);
        var head = c.Received;
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", head);
        Assert.Contains("Content-Type: text/event-stream\r\n", head);
        Assert.Contains("Cache-Control: no-cache\r\n", head);
        Assert.Contains("X-Accel-Buffering: no\r\n", head);
        Assert.Contains("Connection: close\r\n", head);
        Assert.DoesNotContain("Content-Length", head);
        Assert.DoesNotContain("chunked", head);
        Assert.Equal("notifications/subscriptions/acknowledged", ack.RootElement.GetProperty("method").GetString());
        Assert.Equal(1, h.Hub.Count);

        rig.Monitor!.Tick(); // ok -> critical
        using var push = await c.NextEventAsync(1);
        Assert.Equal("notifications/resources/updated", push.RootElement.GetProperty("method").GetString());
        Assert.Equal(7, push.RootElement.GetProperty("params").GetProperty("_meta")
            .GetProperty("io.modelcontextprotocol/subscriptionId").GetInt32());

        await h.StopAsync();
        using var done = await c.NextEventAsync(2);
        Assert.Equal(7, done.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("complete", done.RootElement.GetProperty("result").GetProperty("resultType").GetString());
        Assert.True(await c.ReachesEofAsync(TimeSpan.FromSeconds(10)));
        await h.WaitForLogAsync("msg=push kind=resources_updated");
        await h.WaitForLogAsync("reason=shutdown");
    }

    [Fact]
    public async Task Keepalive_comment_is_sent_when_idle()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("POST", "/mcp", ListenBody(), HttpHarness.Modern("subscriptions/listen")));
        await c.ReadUntilAsync("\n\n:\n\n");
    }

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Client_disconnect_removes_the_subscription(bool unix)
    {
        await using var h = HttpHarness.Start(unix, options: Patient with { Keepalive = TimeSpan.FromSeconds(30) });
        var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("POST", "/mcp", ListenBody(), HttpHarness.Modern("subscriptions/listen")));
        using (await c.NextEventAsync(0))
        {
        }

        Assert.Equal(1, h.Hub.Count);
        c.Dispose();
        for (var i = 0; i < 300 && h.Hub.Count != 0; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(0, h.Hub.Count);
        await h.WaitForLogAsync("reason=client_closed");
    }

    [Fact]
    public async Task Listen_with_a_full_hub_is_503()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        for (var i = 0; i < 32; i++) Assert.True(h.Hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
        var r = await h.SendAsync("POST", "/mcp", ListenBody(), HttpHarness.Modern("subscriptions/listen"));
        Assert.Equal(503, r.Status);
        Assert.Equal("1", r.Headers["Retry-After"]);
    }

    // ---- SSE: legacy GET ----

    [Theory]
    [MemberData(nameof(Transports))]
    public async Task Get_stream_starts_with_the_current_status_then_pushes(bool unix)
    {
        var rig = new TestRig(calmRoot: true, monitorScript: TestRig.CritThenOk());
        await using var h = HttpHarness.Start(unix, rig, options: Patient with { Keepalive = TimeSpan.FromSeconds(30) });
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("GET", "/mcp", null, "Accept: text/event-stream"));

        using var first = await c.NextEventAsync(0);
        Assert.Equal("notifications/message", first.RootElement.GetProperty("method").GetString());
        Assert.Equal("ok", first.RootElement.GetProperty("params").GetProperty("data").GetProperty("status").GetString());
        Assert.Contains("Content-Type: text/event-stream", c.Received);
        Assert.DoesNotContain("\nid:", c.Received); // no event ids

        rig.Monitor!.Tick();
        using var push = await c.NextEventAsync(1);
        Assert.Equal("critical", push.RootElement.GetProperty("params").GetProperty("data").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Get_first_event_uses_the_monitors_effective_status_when_there_is_one()
    {
        var rig = new TestRig(calmRoot: true, monitorScript: TestRig.CritThenOk(), ticks: 1);
        await using var h = HttpHarness.Start(false, rig, options: Patient);
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("GET", "/mcp", null, "Accept: text/event-stream", "Last-Event-ID: 5"));
        using var first = await c.NextEventAsync(0);
        Assert.Equal("critical", first.RootElement.GetProperty("params").GetProperty("data").GetProperty("status").GetString());
    }

    [Fact]
    public async Task Get_without_event_stream_accept_is_406()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        Assert.Equal(406, (await h.SendAsync("GET", "/mcp")).Status);
        Assert.Equal(406, (await h.SendAsync("GET", "/mcp", null, "Accept: application/json")).Status);
    }

    [Fact]
    public async Task Get_stream_ends_cleanly_on_shutdown_without_a_completion_message()
    {
        await using var h = HttpHarness.Start(false, options: Patient with { Keepalive = TimeSpan.FromSeconds(30) });
        using var c = await h.ConnectAsync();
        await c.SendAsync(RawClient.Request("GET", "/mcp", null, "Accept: text/event-stream"));
        using (await c.NextEventAsync(0))
        {
        }

        await h.StopAsync();
        Assert.True(await c.ReachesEofAsync(TimeSpan.FromSeconds(10)));
        Assert.Single(c.Events());
    }

    // ---- shutdown and sockets ----

    [Fact]
    public async Task Stop_closes_the_listener_so_new_connections_fail()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var endpoint = h.Endpoint;
        await h.StopAsync();
        await Assert.ThrowsAnyAsync<SocketException>(async () =>
        {
            using var c = await RawClient.ConnectAsync(endpoint);
        });
    }

    [Fact]
    public async Task Unix_socket_has_the_requested_mode_and_is_removed_on_dispose()
    {
        var h = HttpHarness.Start(true, options: Patient, socketMode: 0x180 /* 0600 */);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(h.SocketPath!));
        await h.DisposeAsync();
        Assert.Equal(UnixFile.Kind.Missing, UnixFile.GetKind(h.SocketPath!));
    }

    [Fact]
    public async Task A_stale_socket_file_is_replaced()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-stale-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "s.sock");
            var original = Path.Combine(dir, "original.sock");
            using (var stale = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            {
                stale.Bind(new UnixDomainSocketEndPoint(original));
                // .NET unlinks a bound socket's path on dispose; a hard link keeps the (now dead) inode, like a crash would.
                using var ln = System.Diagnostics.Process.Start("ln", [original, path])!;
                await ln.WaitForExitAsync(TestContext.Current.CancellationToken);
                Assert.Equal(0, ln.ExitCode);
            }

            Assert.Equal(UnixFile.Kind.Socket, UnixFile.GetKind(path));

            using var rig = new TestRig(calmRoot: true);
            var hub = new SubscriberHub(new Log(TextWriter.Null, LogLevel.Error));
            using var server = new McpHttpServer(new ListenAddress.Unix(path), 0x1B0, null, rig.Server, hub, rig.Health, null,
                new Log(TextWriter.Null, LogLevel.Error), Patient);
            server.Start();
            using var cts = new CancellationTokenSource();
            var run = server.RunAsync(cts.Token);

            using var c = await RawClient.ConnectAsync(new UnixDomainSocketEndPoint(path));
            await c.SendAsync(RawClient.Request("POST", "/mcp", Discover, HttpHarness.Modern("server/discover")));
            Assert.Equal(200, (await c.ReadResponseAsync()).Status);

            await cts.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_regular_file_at_the_socket_path_makes_startup_fail_and_is_kept()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-file-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "precious.txt");
            File.WriteAllText(path, "keep me");
            using var rig = new TestRig(calmRoot: true);
            var hub = new SubscriberHub(new Log(TextWriter.Null, LogLevel.Error));
            using var server = new McpHttpServer(new ListenAddress.Unix(path), 0x1B0, null, rig.Server, hub, rig.Health, null,
                new Log(TextWriter.Null, LogLevel.Error));
            var ex = Assert.Throws<InvalidOperationException>(server.Start);
            Assert.Contains("not a socket", ex.Message);
            Assert.Equal("keep me", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_directory_at_the_socket_path_makes_startup_fail()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sysmon-dir-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        try
        {
            using var rig = new TestRig(calmRoot: true);
            var hub = new SubscriberHub(new Log(TextWriter.Null, LogLevel.Error));
            using var server = new McpHttpServer(new ListenAddress.Unix(dir), 0x1B0, null, rig.Server, hub, rig.Health, null,
                new Log(TextWriter.Null, LogLevel.Error));
            Assert.Throws<InvalidOperationException>(server.Start);
            Assert.True(Directory.Exists(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_live_socket_is_not_stolen()
    {
        await using var first = HttpHarness.Start(true, options: Patient);
        using var rig = new TestRig(calmRoot: true);
        var hub = new SubscriberHub(new Log(TextWriter.Null, LogLevel.Error));
        using var second = new McpHttpServer(new ListenAddress.Unix(first.SocketPath!), 0x1B0, null, rig.Server, hub, rig.Health, null,
            new Log(TextWriter.Null, LogLevel.Error));
        Assert.Throws<InvalidOperationException>(second.Start);
        Assert.Equal(UnixFile.Kind.Socket, UnixFile.GetKind(first.SocketPath!));
        Assert.Equal(200, (await first.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover"))).Status);
    }

    [Fact]
    public async Task A_server_that_did_not_create_the_socket_does_not_delete_it_on_dispose()
    {
        await using var first = HttpHarness.Start(true, options: Patient);
        using var rig = new TestRig(calmRoot: true);
        var hub = new SubscriberHub(new Log(TextWriter.Null, LogLevel.Error));
        var second = new McpHttpServer(new ListenAddress.Unix(first.SocketPath!), 0x1B0, null, rig.Server, hub, rig.Health, null,
            new Log(TextWriter.Null, LogLevel.Error));
        Assert.Throws<InvalidOperationException>(second.Start);
        second.Dispose();
        Assert.Equal(UnixFile.Kind.Socket, UnixFile.GetKind(first.SocketPath!));
    }

    [Fact]
    public async Task Concurrent_requests_all_succeed()
    {
        await using var h = HttpHarness.Start(false, options: Patient);
        var tasks = Enumerable.Range(0, 30).Select(_ =>
            h.SendAsync("POST", "/mcp", Discover, HttpHarness.Modern("server/discover")));
        var all = await Task.WhenAll(tasks);
        Assert.All(all, r => Assert.Equal(200, r.Status));
    }
}
