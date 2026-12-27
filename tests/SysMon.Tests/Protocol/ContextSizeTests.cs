using System.Text;
using System.Text.Json;
using SysMon.Events;
using SysMon.Protocol;
using SysMon.Protocol.Payloads;
using SysMon.Protocol.Tools;

namespace SysMon.Tests.Protocol;

/// <summary>What the server puts into a model's context: the tool list in every session, the default payloads per call.</summary>
public sealed class ContextSizeTests : IDisposable
{
    private readonly TestRig _rig = new(monitorScript: TestRig.CritThenOk(), ticks: 3);

    public void Dispose() => _rig.Dispose();

    private JsonElement Payload(string tool, string args = "{}")
    {
        using var doc = _rig.CallTool(tool, args);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
        return result.GetProperty("structuredContent").Clone();
    }

    private string Error(string tool, string args)
    {
        using var doc = _rig.CallTool(tool, args);
        var result = doc.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("isError").GetBoolean());
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static string[] Names(JsonElement o) => [.. o.EnumerateObject().Select(p => p.Name)];

    // Raise these only on purpose: clients without tool search send all of it to the model in every session. Fields and rules
    // belong into Details.
    [Fact]
    public void The_tool_list_stays_small()
    {
        var total = 0;
        foreach (var t in _rig.Registry.Tools)
        {
            Assert.True(t.Description.Length <= 160, $"{t.Name}: {t.Description.Length} characters");
            total += t.Name.Length + t.Description.Length + t.InputSchema.Length;
        }

        Assert.True(total <= 2600, $"names, descriptions and input schemas: {total} characters");
    }

    [Fact]
    public void Every_detail_argument_says_what_it_adds()
    {
        var texts = new List<string>();
        foreach (var name in new[] { "health", "containers", "events" })
        {
            using var schema = JsonDocument.Parse(_rig.Registry.Find(name)!.InputSchema);
            texts.Add(schema.RootElement.GetProperty("properties").GetProperty("detail").GetProperty("description").GetString()!);
        }

        Assert.All(texts, t => Assert.StartsWith("Adds ", t));
        Assert.Equal(3, texts.Distinct().Count());
    }

    [Fact]
    public void Describe_returns_the_full_explanation_of_every_tool()
    {
        foreach (var t in _rig.Registry.Tools.Where(t => t.Name != DescribeTool.ToolName))
        {
            var p = Payload("describe", $$"""{"tool":"{{t.Name}}"}""");
            Assert.Equal(t.Name, p.GetProperty("tool").GetString());
            Assert.Equal(t.Details, p.GetProperty("description").GetString());
        }

        Assert.Contains("io_queue_min", Payload("describe", """{"tool":"health"}""").GetProperty("description").GetString()!);
        Assert.Contains("is required, one of: health, memory", Error("describe", "{}"));
        Assert.Contains("must be one of: health, memory", Error("describe", """{"tool":"nope"}"""));
    }

    [Fact]
    public void Listed_tools_are_filtered_in_the_fixed_order_but_all_stay_callable()
    {
        var all = _rig.Registry.Tools;
        var server = new McpServer(new ToolRegistry(all, ["containers", "health"]), _rig.Health, "9.9.9");
        using var list = TestRig.Json(server.Handle(Encoding.UTF8.GetBytes(TestRig.ModernBody("tools/list")), TestRig.ModernHttp("tools/list")));
        Assert.Equal(["health", "containers", "describe"],
            list.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!));

        var call = TestRig.ModernBody("tools/call", "\"name\":\"memory\",\"arguments\":{},");
        using var memory = TestRig.Json(server.Handle(Encoding.UTF8.GetBytes(call), TestRig.ModernHttp("tools/call", "memory")));
        Assert.False(memory.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
        Assert.Equal(all, new ToolRegistry(all).Listed);
    }

    [Fact]
    public void Health_is_compact_unless_detail_is_asked_for()
    {
        var p = Payload("health");
        Assert.Equal(["status", "reasons", "notes", "memory"], Names(p));
        Assert.StartsWith("disk /root not checked", Assert.Single(p.GetProperty("notes").EnumerateArray()).GetString()); // hidden in the fixture
        Assert.Equal(["ram_available_mib", "ram_available_pct", "swap_free_pct"], Names(p.GetProperty("memory")));
        Assert.True(Payload("health", """{"detail":true}""").TryGetProperty("server_rss_mib", out _));
        Assert.Contains("'detail' must be a boolean", Error("health", """{"detail":"yes"}"""));
    }

    [Fact]
    public void Containers_are_compact_unless_detail_is_asked_for()
    {
        var p = Payload("containers", """{"limit":3}""");
        Assert.Equal(["containers_total", "containers"], Names(p));
        var rows = p.GetProperty("containers").EnumerateArray().ToArray();
        Assert.Equal("java", rows[0].GetProperty("main_process").GetString());
        Assert.Equal(1024.0, rows[0].GetProperty("memory_anon_mib").GetDouble());
        Assert.False(rows[1].TryGetProperty("memory_anon_mib", out _)); // no memory.stat
        Assert.False(rows[0].TryGetProperty("memory_max_mib", out _)); // unlimited
        Assert.False(rows[0].TryGetProperty("kind", out _));
        Assert.Equal(1024.0, rows[1].GetProperty("memory_max_mib").GetDouble());
        Assert.Equal("build", rows[2].GetProperty("kind").GetString());
        Assert.All(rows, r => Assert.False(r.TryGetProperty("cgroup", out _) || r.TryGetProperty("io_read_mib_s", out _)));
        Assert.Contains(Payload("containers", """{"sort":"io"}""").GetProperty("containers").EnumerateArray(), r => r.TryGetProperty("io_read_mib_s", out _));
    }

    [Fact]
    public void Events_are_compact_and_say_when_there_are_more()
    {
        var at = new DateTimeOffset(2026, 12, 26, 6, 0, 0, TimeSpan.Zero);
        var snapshot = EventSnapshot.Empty with { RamAvailablePct = 8.14, PsiCpuSomeAvg10 = 40 };
        SysEvent[] events =
        [
            new(at, SysEvent.StatusKind, "ok", "warn", ["RAM"], null, snapshot),
            new(at, SysEvent.KillKind, null, null, null, new EventKill(null, "SIGKILL", 5, "x", 200, 0, "root", 1, "sh", "/a/b", "docker-1.scope", "eff86e7b774b",
                "kernel", "kernel", "memcg", "/a/b", 200, 0), EventSnapshot.Empty),
            new(at, SysEvent.ServiceKind, null, "ok", null, null, EventSnapshot.Empty, Service: new EventService("start", "9.9.9")),
        ];
        Assert.Equal(
            """{"events":[{"at":"2026-12-26T06:00:00.000Z","kind":"status","from":"ok","to":"warn","reasons":["RAM"],"snapshot":{"ram_available_pct":8.1}},"""
            + """{"at":"2026-12-26T06:00:00.000Z","kind":"kill","kill":{"killer":"kernel","signal":"SIGKILL","pid":5,"name":"x","rss_mib":200,"user":"root","parent":"sh","container_id":"eff86e7b774b","constraint":"memcg","memory_max_mib":200}},"""
            + """{"at":"2026-12-26T06:00:00.000Z","kind":"service","to":"ok","service":{"action":"start","version":"9.9.9"}}]}""",
            Encoding.UTF8.GetString(JsonOut.Write(w => EventsPayload.WriteCompact(w, true, events, 0, false))));
        Assert.Equal("""{"persistent":false,"events":[],"truncated":true,"dropped_total":2}""",
            Encoding.UTF8.GetString(JsonOut.Write(w => EventsPayload.WriteCompact(w, false, [], 2, true))));
    }

    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void Ten_events_by_default(int recorded, bool truncated)
    {
        var time = new Monitor.ManualTimeProvider(Monitor.SampleBuilder.T0);
        var store = new EventStore(null, time);
        for (var i = 0; i < recorded; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            store.Record(() => new SysEvent(time.GetUtcNow(), SysEvent.StatusKind, "ok", "warn", [], null, EventSnapshot.Empty));
        }

        using var doc = JsonDocument.Parse(JsonOut.Write(Assert.IsType<ToolOk>(new EventsTool(store).Run(null)).Write));
        Assert.Equal(10, doc.RootElement.GetProperty("events").GetArrayLength());
        Assert.Equal(truncated, doc.RootElement.TryGetProperty("truncated", out _));
    }
}
