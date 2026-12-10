using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SysMon.Hosting;
using SysMon.Push;
using SysMon.Tests.Protocol;
using SysMon.Transports;

namespace SysMon.Tests.Transports;

internal sealed class StdioHarness : IDisposable
{
    private readonly Pipe _in = new();
    private readonly Pipe _out = new();
    private readonly StreamReader _reader;
    private readonly CancellationTokenSource _stop = new();
    private readonly StdioTransport _transport;
    private readonly TextWriter _logSync;

    public StdioHarness(TestRig rig)
    {
        Log = new StringWriter();
        // Writes go through a synchronized wrapper (it locks on itself), so LogText can read under the same lock.
        _logSync = TextWriter.Synchronized(Log);
        var log = new Log(_logSync, LogLevel.Debug);
        Hub = new SubscriberHub(log);
        if (rig.Monitor is { } monitor) monitor.Changed += Hub.OnChanged;
        _transport = new StdioTransport(_in.Reader.AsStream(), _out.Writer.AsStream(), rig.Server, Hub, log);
        Run = _transport.RunAsync(_stop.Token);
        _reader = new StreamReader(_out.Reader.AsStream(), Encoding.UTF8);
    }

    public StringWriter Log { get; }

    public SubscriberHub Hub { get; }

    public Task Run { get; }

    public async Task SendAsync(string line) => await SendRawAsync(Encoding.UTF8.GetBytes(line + "\n"));

    public async Task SendRawAsync(byte[] bytes)
    {
        await _in.Writer.WriteAsync(bytes, TestContext.Current.CancellationToken);
    }

    public void CloseInput() => _in.Writer.Complete();

    public void RequestStop() => _stop.Cancel();

    /// <summary>The next stdout line parsed as JSON; fails the test after 5 s.</summary>
    public async Task<JsonDocument> ReadAsync()
    {
        var line = await _reader.ReadLineAsync(TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.NotNull(line);
        return JsonDocument.Parse(line);
    }

    public async Task<string?> ReadRawAsync() =>
        await _reader.ReadLineAsync(TestContext.Current.CancellationToken)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

    /// <summary>
    /// Waits up to 5 s for <paramref name="text"/> in the log. The transport logs a line after writing its stdout
    /// message, so a test that has just read that message can be ahead of the log.
    /// </summary>
    public async Task WaitForLogAsync(string text)
    {
        for (var i = 0; i < 500 && !LogText().Contains(text, StringComparison.Ordinal); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Contains(text, LogText());
    }

    private string LogText()
    {
        lock (_logSync) return Log.ToString();
    }

    public async Task WaitForSubscribersAsync(int count)
    {
        for (var i = 0; i < 500 && Hub.Count != count; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(count, Hub.Count);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _transport.Dispose();
        _stop.Dispose();
    }
}

public class StdioTransportTests
{
    private const string Listen =
        "\"notifications\":{\"resourceSubscriptions\":[\"sysmon://health\"]},";

    private static string ListenRequest(string id) => TestRig.ModernBody("subscriptions/listen", Listen, id);

    [Fact]
    public async Task Modern_request_gets_a_reply()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync(TestRig.ModernBody("server/discover"));
        using var reply = await h.ReadAsync();
        Assert.Equal(1, reply.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("complete", reply.RootElement.GetProperty("result").GetProperty("resultType").GetString());
    }

    [Fact]
    public async Task Legacy_initialize_then_tools_call()
    {
        using var rig = new TestRig(calmRoot: true);
        using var h = new StdioHarness(rig);
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\","
                          + "\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"1\"}}}");
        using (var init = await h.ReadAsync())
            Assert.Equal("2025-06-18", init.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());

        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/call\",\"params\":{\"name\":\"health\",\"arguments\":{}}}");
        using var call = await h.ReadAsync();
        Assert.Equal(2, call.RootElement.GetProperty("id").GetInt32());
        Assert.False(call.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(1, h.Hub.Count); // the legacy push subscriber
    }

    [Fact]
    public async Task Legacy_session_gets_status_pushes_after_initialize()
    {
        using var rig = new TestRig(monitorScript: TestRig.CritThenOk());
        using var h = new StdioHarness(rig);
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}");
        using (await h.ReadAsync())
        {
        }

        // The legacy subscriber is added after the initialize reply is written; a tick before that is not pushed.
        await h.WaitForSubscribersAsync(1);
        rig.Monitor!.Tick();
        using var push = await h.ReadAsync();
        Assert.Equal("notifications/message", push.RootElement.GetProperty("method").GetString());
        Assert.Equal("critical", push.RootElement.GetProperty("params").GetProperty("data").GetProperty("status").GetString());
        await h.WaitForLogAsync("msg=push kind=legacy_message");
    }

    [Fact]
    public async Task A_second_initialize_does_not_add_a_second_subscriber()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        const string init = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\"}}";
        await h.SendAsync(init);
        using (await h.ReadAsync())
        {
        }

        await h.SendAsync(init);
        using (await h.ReadAsync())
        {
        }

        Assert.Equal(1, h.Hub.Count);
    }

    [Fact]
    public async Task Empty_lines_and_notifications_produce_no_output()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendRawAsync("\n\r\n   \n"u8.ToArray());
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
        await h.SendAsync(TestRig.ModernBody("server/discover", id: "9"));
        using var reply = await h.ReadAsync();
        Assert.Equal(9, reply.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Invalid_json_gets_a_parse_error_and_the_loop_continues()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync("{not json");
        using var err = await h.ReadAsync();
        Assert.Equal(-32700, err.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        await h.SendAsync(TestRig.ModernBody("server/discover", id: "2"));
        using var ok = await h.ReadAsync();
        Assert.Equal(2, ok.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Over_long_line_is_discarded_and_answered_with_invalid_request()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)'a');
        for (var i = 0; i < 17; i++) await h.SendRawAsync(chunk); // 1.06 MiB without a newline
        await h.SendAsync("tail-of-the-long-line");
        await h.SendAsync(TestRig.ModernBody("server/discover", id: "3"));

        using var err = await h.ReadAsync();
        Assert.Equal(-32600, err.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, err.RootElement.GetProperty("id").ValueKind);
        using var ok = await h.ReadAsync();
        Assert.Equal(3, ok.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Listen_sends_the_ack_first_then_pushes()
    {
        using var rig = new TestRig(monitorScript: TestRig.CritThenOk());
        using var h = new StdioHarness(rig);
        await h.SendAsync(ListenRequest("5"));
        using var ack = await h.ReadAsync();
        Assert.Equal("notifications/subscriptions/acknowledged", ack.RootElement.GetProperty("method").GetString());
        Assert.Equal(5, ack.RootElement.GetProperty("params").GetProperty("_meta")
            .GetProperty("io.modelcontextprotocol/subscriptionId").GetInt32());

        rig.Monitor!.Tick();
        using var push = await h.ReadAsync();
        Assert.Equal("notifications/resources/updated", push.RootElement.GetProperty("method").GetString());
        Assert.Equal("sysmon://health", push.RootElement.GetProperty("params").GetProperty("uri").GetString());
        await h.WaitForLogAsync("msg=\"subscription opened\" kind=modern_listen");
    }

    [Fact]
    public async Task Cancelled_notification_stops_the_pushes()
    {
        using var rig = new TestRig(monitorScript: TestRig.CritThenOk());
        using var h = new StdioHarness(rig);
        await h.SendAsync(ListenRequest("5"));
        using (await h.ReadAsync())
        {
        }

        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":5}}");
        await h.WaitForSubscribersAsync(0);

        rig.Monitor!.Tick(); // a status change nobody listens to
        await h.SendAsync(TestRig.ModernBody("server/discover", id: "6"));
        using var next = await h.ReadAsync();
        Assert.Equal(6, next.RootElement.GetProperty("id").GetInt32()); // not a push, and no ListenComplete either
        await h.WaitForLogAsync("reason=cancelled");
    }

    [Fact]
    public async Task Cancelling_an_unknown_id_is_a_no_op()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/cancelled\",\"params\":{\"requestId\":99}}");
        await h.SendAsync(TestRig.ModernBody("server/discover", id: "7"));
        using var next = await h.ReadAsync();
        Assert.Equal(7, next.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task Eof_completes_active_listens_and_returns()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync(ListenRequest("\"abc\""));
        using (await h.ReadAsync())
        {
        }

        h.CloseInput();
        using var done = await h.ReadAsync();
        Assert.Equal("abc", done.RootElement.GetProperty("id").GetString());
        Assert.Equal("complete", done.RootElement.GetProperty("result").GetProperty("resultType").GetString());
        Assert.Equal("abc", done.RootElement.GetProperty("result").GetProperty("_meta")
            .GetProperty("io.modelcontextprotocol/subscriptionId").GetString());
        await h.Run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, h.Hub.Count);
    }

    [Fact]
    public async Task Stop_signal_also_completes_listens_and_returns_while_stdin_is_still_open()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync(ListenRequest("1"));
        using (await h.ReadAsync())
        {
        }

        h.RequestStop();
        using var done = await h.ReadAsync();
        Assert.Equal("complete", done.RootElement.GetProperty("result").GetProperty("resultType").GetString());
        await h.Run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Too_many_subscriptions_is_an_error_reply()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        for (var i = 0; i < 32; i++) Assert.True(h.Hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
        await h.SendAsync(ListenRequest("8"));
        using var err = await h.ReadAsync();
        Assert.Equal(8, err.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(-32603, err.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("too many subscriptions", err.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Every_request_is_logged_with_a_dash_status()
    {
        using var rig = new TestRig();
        using var h = new StdioHarness(rig);
        await h.SendAsync(TestRig.ModernBody("server/discover"));
        using (await h.ReadAsync())
        {
        }

        await h.WaitForLogAsync("msg=request transport=stdio rpc_method=server/discover");
        await h.WaitForLogAsync("status=-");
    }
}

public class StdoutWriterTests
{
    [Fact]
    public async Task Concurrent_writes_never_mix_within_a_line()
    {
        var ms = new MemoryStream();
        using var writer = new StdoutWriter(ms);
        var ct = TestContext.Current.CancellationToken;
        var tasks = Enumerable.Range(0, 50).Select(i => Task.Run(async () =>
        {
            for (var j = 0; j < 20; j++)
                await writer.WriteAsync(Encoding.UTF8.GetBytes("{\"i\":" + i + ",\"pad\":\"" + new string('x', 200 + i) + "\"}"), ct);
        }, ct));
        await Task.WhenAll(tasks);

        var lines = Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\n').Split('\n');
        Assert.Equal(1000, lines.Length);
        foreach (var line in lines) using (JsonDocument.Parse(line)) { }
    }
}
