using System.Text.Json;
using SysMon.Events;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Protocol;

public sealed class EventsToolTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sysmon-evtool-" + Guid.NewGuid().ToString("N"));
    private readonly ManualTimeProvider _time = new(SampleBuilder.T0);
    private readonly EventStore _store;
    private readonly McpServer _server;

    public EventsToolTests()
    {
        Directory.CreateDirectory(_dir);
        _store = new EventStore(_dir, _time);
        var reader = new MetricsReader(new ProcFs(Path.Combine(Fixture.Dir, "root")));
        var sampler = new Sampler(reader, _time);
        var health = new HealthService(sampler, Thresholds.Default, null);
        var registry = ToolRegistry.Create(reader, new EarlyOomReader(new FakeRunner(_ => new CommandResult(true, "active"))), health, null, _time, events: _store);
        _server = new McpServer(registry, health, "9.9.9");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private JsonElement Call(string args, bool expectError = false)
    {
        var body = TestRig.ModernBody("tools/call", "\"name\":\"events\",\"arguments\":" + args + ",");
        var reply = Assert.IsType<Reply>(_server.Handle(System.Text.Encoding.UTF8.GetBytes(body), TestRig.ModernHttp("tools/call", "events")));
        var result = JsonDocument.Parse(reply.Body).RootElement.GetProperty("result").Clone();
        Assert.Equal(expectError, result.GetProperty("isError").GetBoolean());
        return expectError ? result : result.GetProperty("structuredContent");
    }

    private void Add(string kind, string to = "warn")
    {
        _time.Advance(TimeSpan.FromMinutes(1));
        var at = _time.GetUtcNow();
        _store.Record(() => kind == "status"
            ? new SysEvent(at, "status", "ok", to, ["r"], null, EventSnapshot.Empty)
            : new SysEvent(at, "kill", null, null, null, new EventKill(null, "SIGTERM", 5, "x", null, null, null, null, null, null, null, null, null), EventSnapshot.Empty));
    }

    [Fact]
    public void Defaults_list_all_events_newest_first_with_persistence_and_retention()
    {
        Add("status", "warn");
        Add("kill");
        Add("status", "critical");
        var p = Call("{}");
        Assert.True(p.GetProperty("persistent").GetBoolean());
        Assert.Equal(48 * 3600, p.GetProperty("retention_s").GetInt64());
        Assert.Equal(0, p.GetProperty("dropped_total").GetInt64());
        var events = p.GetProperty("events").EnumerateArray().ToArray();
        Assert.Equal(["status", "kill", "status"], events.Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal("critical", events[0].GetProperty("to").GetString());
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("from").ValueKind);
        Assert.Equal(JsonValueKind.Null, events[1].GetProperty("reasons").ValueKind);
        Assert.Equal(JsonValueKind.Null, events[0].GetProperty("kill").ValueKind);
        Assert.Equal(5, events[1].GetProperty("kill").GetProperty("pid").GetInt32());
    }

    [Fact]
    public void Kind_limit_and_window_filter()
    {
        Add("status");
        Add("kill");
        Add("status");
        Add("kill");
        Assert.Equal(2, Call("{\"kind\":\"kill\"}").GetProperty("events").GetArrayLength());
        Assert.Equal(2, Call("{\"kind\":\"status\"}").GetProperty("events").GetArrayLength());
        Assert.Equal(4, Call("{\"kind\":\"all\"}").GetProperty("events").GetArrayLength());
        Assert.Equal(1, Call("{\"limit\":1}").GetProperty("events").GetArrayLength());
        Assert.Equal(1, Call("{\"limit\":0}").GetProperty("events").GetArrayLength()); // clamped up to 1
        Assert.Equal(2, Call("{\"window_s\":90}").GetProperty("events").GetArrayLength());
        Assert.Equal(4, Call("{\"window_s\":99999999}").GetProperty("events").GetArrayLength()); // clamped to the retention
    }

    [Fact]
    public void The_service_kind_filters_service_events()
    {
        Add("status");
        _store.Record(() => new SysEvent(_time.GetUtcNow(), SysEvent.ServiceKind, null, "ok", null, null, EventSnapshot.Empty,
            Service: new EventService("start", "9.9.9")));
        Add("kill");
        var events = Call("{\"kind\":\"service\"}").GetProperty("events");
        var e = Assert.Single(events.EnumerateArray());
        Assert.Equal("service", e.GetProperty("kind").GetString());
        Assert.Equal("start", e.GetProperty("service").GetProperty("action").GetString());
        Assert.Equal("9.9.9", e.GetProperty("service").GetProperty("version").GetString());
        Assert.Equal("ok", e.GetProperty("to").GetString());
        Assert.Equal(JsonValueKind.Null, Call("{\"kind\":\"status\"}").GetProperty("events")[0].GetProperty("service").ValueKind);
        Assert.Equal(3, Call("{}").GetProperty("events").GetArrayLength());
    }

    [Fact]
    public void Bad_arguments_are_tool_errors()
    {
        Assert.Contains("kind", Call("{\"kind\":\"other\"}", true).GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("limit", Call("{\"limit\":\"x\"}", true).GetProperty("content")[0].GetProperty("text").GetString());
        Assert.Contains("window_s", Call("{\"window_s\":1.5}", true).GetProperty("content")[0].GetProperty("text").GetString());
    }

    [Fact]
    public void A_memory_only_store_says_persistent_false()
    {
        var tool = new EventsTool(new EventStore(null, _time));
        var ok = Assert.IsType<ToolOk>(tool.Run(null));
        var bytes = JsonOut.Write(ok.Write);
        using var doc = JsonDocument.Parse(bytes);
        Assert.False(doc.RootElement.GetProperty("persistent").GetBoolean());
        Assert.Equal(0, doc.RootElement.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public void The_event_schema_declares_exactly_the_properties_an_event_has()
    {
        Add("status");
        Add("kill");
        var tool = new EventsTool(_store);
        using var schema = JsonDocument.Parse(tool.OutputSchema);
        var item = schema.RootElement.GetProperty("properties").GetProperty("events").GetProperty("items");
        var declared = item.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
        Assert.Equal(declared, item.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray());
        foreach (var e in Call("{}").GetProperty("events").EnumerateArray())
        {
            Assert.Equal(declared, e.EnumerateObject().Select(p => p.Name).Order().ToArray());
            var snap = item.GetProperty("properties").GetProperty("snapshot").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
            Assert.Equal(snap, e.GetProperty("snapshot").EnumerateObject().Select(p => p.Name).Order().ToArray());
        }

        var killProps = item.GetProperty("properties").GetProperty("kill").GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
        var kill = Call("{\"kind\":\"kill\"}").GetProperty("events")[0].GetProperty("kill");
        Assert.Equal(killProps, kill.EnumerateObject().Select(p => p.Name).Order().ToArray());
        using var input = JsonDocument.Parse(tool.InputSchema);
        Assert.False(input.RootElement.GetProperty("additionalProperties").GetBoolean());
    }
}
