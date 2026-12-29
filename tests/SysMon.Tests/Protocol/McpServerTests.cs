using System.Text;
using System.Text.Json;
using SysMon.Hosting;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;
using static SysMon.Tests.Protocol.TestRig;

namespace SysMon.Tests.Protocol;

public sealed class McpServerTests : IDisposable
{
    private readonly TestRig _rig = new(monitorScript: [SampleBuilder.Make(availablePct: 50)], ticks: 3);

    public void Dispose() => _rig.Dispose();

    private static readonly string[] ToolOrder =
        ["health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks", "disk", "containers", "events", "describe"];

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"TEXT"}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"TEXT"}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"TEXT"}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"method":"ping","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"TEXT"}}}""")]
    public void An_error_repeats_only_the_start_of_a_long_text(string json)
    {
        // The answer waits in memory until the client has read it, and each "<" takes six bytes there.
        foreach (var ctx in new[] { Stdio, LegacyHttp(), ModernHttp("ping") })
        {
            var reply = Assert.IsType<Reply>(_rig.Send(json.Replace("TEXT", new string('<', 60_000), StringComparison.Ordinal), ctx));
            Assert.InRange(reply.Body.Length, 1, 5_000);
            using var doc = Json(reply);
            Assert.True(doc.RootElement.TryGetProperty("error", out _));
        }
    }

    [Fact]
    public void A_quoted_text_is_cut_after_200_characters_and_not_inside_one()
    {
        Assert.Equal(new string('a', 200), Quote.Cut(new string('a', 200)));
        Assert.Equal(new string('a', 200) + "…", Quote.Cut(new string('a', 201)));
        Assert.Equal(new string('a', 199) + "…", Quote.Cut(new string('a', 199) + "😀"));
    }

    // ---- modern ----

    [Fact]
    public void Modern_discover_lists_versions_capabilities_instructions_and_cache_fields()
    {
        using var doc = Json(_rig.Send(ModernBody("server/discover"), ModernHttp("server/discover")));
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("2.0", doc.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("complete", result.GetProperty("resultType").GetString());
        Assert.Equal(ProtocolVersions.All, result.GetProperty("supportedVersions").EnumerateArray().Select(e => e.GetString()!));
        var caps = result.GetProperty("capabilities");
        Assert.Equal(JsonValueKind.Object, caps.GetProperty("tools").ValueKind);
        Assert.True(caps.GetProperty("resources").GetProperty("subscribe").GetBoolean());
        Assert.False(caps.TryGetProperty("subscriptions", out _));
        Assert.Contains("call the health tool", result.GetProperty("instructions").GetString(), StringComparison.Ordinal);
        Assert.Equal(3_600_000, result.GetProperty("ttlMs").GetInt32());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
        var info = result.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo");
        Assert.Equal("sysmon", info.GetProperty("name").GetString());
        Assert.Equal("9.9.9", info.GetProperty("version").GetString());
        Assert.False(result.TryGetProperty("serverInfo", out _));
    }

    [Fact]
    public void Modern_tools_list_is_ordered_annotated_and_cacheable()
    {
        using var doc = Json(_rig.Send(ModernBody("tools/list"), ModernHttp("tools/list")));
        var result = doc.RootElement.GetProperty("result");
        var tools = result.GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(ToolOrder, tools.Select(t => t.GetProperty("name").GetString()!));
        foreach (var t in tools)
        {
            var a = t.GetProperty("annotations");
            Assert.True(a.GetProperty("readOnlyHint").GetBoolean());
            Assert.False(a.GetProperty("destructiveHint").GetBoolean());
            Assert.True(a.GetProperty("idempotentHint").GetBoolean());
            Assert.False(a.GetProperty("openWorldHint").GetBoolean());
            Assert.Equal("object", t.GetProperty("inputSchema").GetProperty("type").GetString());
            Assert.Equal(JsonValueKind.Object, t.GetProperty("outputSchema").ValueKind);
            Assert.False(string.IsNullOrEmpty(t.GetProperty("title").GetString()));
        }
        Assert.Contains("Call it before heavy parallel work.",
            tools[0].GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal(3_600_000, result.GetProperty("ttlMs").GetInt32());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
        Assert.Equal("complete", result.GetProperty("resultType").GetString());
    }

    [Theory]
    [InlineData("health")]
    [InlineData("memory")]
    [InlineData("pressure")]
    [InlineData("zram")]
    [InlineData("load")]
    [InlineData("top_memory_processes")]
    [InlineData("earlyoom")]
    [InlineData("peaks")]
    [InlineData("disk")]
    public void Modern_tools_call_returns_text_and_identical_structured_content(string tool)
    {
        using var doc = _rig.CallTool(tool);
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("complete", result.GetProperty("resultType").GetString());
        Assert.False(result.GetProperty("isError").GetBoolean());
        var content = Assert.Single(result.GetProperty("content").EnumerateArray());
        Assert.Equal("text", content.GetProperty("type").GetString());
        var text = content.GetProperty("text").GetString()!;
        Assert.DoesNotContain('\n', text);
        using var parsed = JsonDocument.Parse(text);
        Assert.Equal(parsed.RootElement.GetRawText(), result.GetProperty("structuredContent").GetRawText());
        Assert.Equal(JsonValueKind.Object, result.GetProperty("structuredContent").ValueKind);
    }

    [Fact]
    public void Modern_tools_call_with_sentinel_encoded_matching_name_header_is_accepted()
    {
        var body = ModernBody("tools/call", "\"name\":\"health\",");
        // "health" has no special characters, but a sentinel-encoded value must still decode and match.
        var encoded = "=?base64?" + Convert.ToBase64String(Encoding.UTF8.GetBytes("health")) + "?=";
        using var doc = Json(_rig.Send(body, ModernHttp("tools/call", encoded)));
        Assert.True(doc.RootElement.TryGetProperty("result", out _));
    }

    [Fact]
    public void Modern_resources_list_has_the_health_resource()
    {
        using var doc = Json(_rig.Send(ModernBody("resources/list"), ModernHttp("resources/list")));
        var result = doc.RootElement.GetProperty("result");
        var r = Assert.Single(result.GetProperty("resources").EnumerateArray());
        Assert.Equal("sysmon://health", r.GetProperty("uri").GetString());
        Assert.Equal("health", r.GetProperty("name").GetString());
        Assert.Equal("System health", r.GetProperty("title").GetString());
        Assert.Equal("application/json", r.GetProperty("mimeType").GetString());
        Assert.Equal(3_600_000, result.GetProperty("ttlMs").GetInt32());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
    }

    [Fact]
    public void Modern_resources_read_returns_health_json_with_ttl_zero()
    {
        var body = ModernBody("resources/read", "\"uri\":\"sysmon://health\",");
        using var doc = Json(_rig.Send(body, ModernHttp("resources/read", "sysmon://health")));
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal(0, result.GetProperty("ttlMs").GetInt32());
        Assert.Equal("public", result.GetProperty("cacheScope").GetString());
        var c = Assert.Single(result.GetProperty("contents").EnumerateArray());
        Assert.Equal("sysmon://health", c.GetProperty("uri").GetString());
        Assert.Equal("application/json", c.GetProperty("mimeType").GetString());
        using var health = JsonDocument.Parse(c.GetProperty("text").GetString()!);
        Assert.True(health.RootElement.TryGetProperty("status", out _));
        Assert.True(health.RootElement.TryGetProperty("memory", out _));
        Assert.False(health.RootElement.TryGetProperty("sampled_at", out _)); // the compact form, like the tool
    }

    [Fact]
    public void Modern_unknown_resource_is_32602()
    {
        var body = ModernBody("resources/read", "\"uri\":\"sysmon://nope\",");
        var outcome = _rig.Send(body, ModernHttp("resources/read", "sysmon://nope"));
        var reply = Assert.IsType<Reply>(outcome);
        Assert.Equal(200, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal("sysmon://nope", doc.RootElement.GetProperty("error").GetProperty("data").GetProperty("uri").GetString());
    }

    [Fact]
    public void Modern_unknown_tool_is_a_protocol_error_32602()
    {
        var body = ModernBody("tools/call", "\"name\":\"nope\",");
        using var doc = Json(_rig.Send(body, ModernHttp("tools/call", "nope")));
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("result", out _));
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("logging/setLevel")]
    [InlineData("initialize")]
    [InlineData("nope/nothing")]
    public void Modern_removed_or_unknown_methods_are_404_with_32601(string method)
    {
        var reply = Assert.IsType<Reply>(_rig.Send(ModernBody(method), ModernHttp(method)));
        Assert.Equal(404, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(1, doc.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public void Modern_method_not_found_over_stdio_is_still_a_json_rpc_error()
    {
        using var doc = Json(_rig.Send(ModernBody("ping"), Stdio));
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void Missing_mcp_method_header_is_400_header_mismatch()
    {
        var ctx = new McpRequestContext(TransportKind.Http, new Dictionary<string, string> { ["mcp-protocol-version"] = M });
        var reply = Assert.IsType<Reply>(_rig.Send(ModernBody("tools/list"), ctx));
        Assert.Equal(400, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        var err = doc.RootElement.GetProperty("error");
        Assert.Equal(-32020, err.GetProperty("code").GetInt32());
        Assert.Equal("Header mismatch: Mcp-Method header is missing", err.GetProperty("message").GetString());
        Assert.False(err.TryGetProperty("data", out _));
    }

    [Fact]
    public void Wrong_mcp_name_header_is_400_header_mismatch()
    {
        var body = ModernBody("tools/call", "\"name\":\"health\",");
        var reply = Assert.IsType<Reply>(_rig.Send(body, ModernHttp("tools/call", "memory")));
        Assert.Equal(400, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(
            "Header mismatch: Mcp-Name header value 'memory' does not match body value 'health'",
            doc.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public void Unsupported_version_is_400_32022_with_supported_and_requested()
    {
        var ctx = new McpRequestContext(TransportKind.Http, new Dictionary<string, string>
        {
            ["mcp-protocol-version"] = "2099-01-01",
            ["mcp-method"] = "tools/list",
        });
        var reply = Assert.IsType<Reply>(_rig.Send(ModernBody("tools/list", version: "2099-01-01"), ctx));
        Assert.Equal(400, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        var err = doc.RootElement.GetProperty("error");
        Assert.Equal(-32022, err.GetProperty("code").GetInt32());
        Assert.Equal("2099-01-01", err.GetProperty("data").GetProperty("requested").GetString());
        Assert.Equal(ProtocolVersions.All, err.GetProperty("data").GetProperty("supported").EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public void Modern_ids_are_echoed_exactly_string_and_integer()
    {
        var s = Assert.IsType<Reply>(_rig.Send(ModernBody("tools/list", id: "\"req-\\u00e9-1\""), ModernHttp("tools/list")));
        Assert.Contains("\"id\":\"req-\\u00e9-1\"", Encoding.UTF8.GetString(s.Body), StringComparison.Ordinal);
        var n = Assert.IsType<Reply>(_rig.Send(ModernBody("tools/list", id: "9007199254740993"), ModernHttp("tools/list")));
        Assert.Contains("\"id\":9007199254740993,", Encoding.UTF8.GetString(n.Body), StringComparison.Ordinal);
    }

    // ---- subscriptions ----

    [Fact]
    public void Listen_honors_only_the_health_uri_and_never_list_changes()
    {
        var p = "\"notifications\":{\"toolsListChanged\":true,\"resourcesListChanged\":true,\"resourceSubscriptions\":[\"sysmon://health\",\"sysmon://other\",\"sysmon://health\"]},";
        var outcome = _rig.Send(ModernBody("subscriptions/listen", p, id: "\"L1\""), ModernHttp("subscriptions/listen"));
        var listen = Assert.IsType<StartListen>(outcome);
        Assert.Equal(Era.Modern, listen.Era);
        Assert.Equal("\"L1\"", Encoding.UTF8.GetString(listen.RawId));
        Assert.Equal(["sysmon://health"], listen.HonoredUris);
        using var ack = JsonDocument.Parse(listen.AckMessage);
        Assert.Equal("notifications/subscriptions/acknowledged", ack.RootElement.GetProperty("method").GetString());
        var ps = ack.RootElement.GetProperty("params");
        Assert.Equal("L1", ps.GetProperty("_meta").GetProperty("io.modelcontextprotocol/subscriptionId").GetString());
        Assert.Equal(["sysmon://health"],
            ps.GetProperty("notifications").GetProperty("resourceSubscriptions").EnumerateArray().Select(e => e.GetString()!));
        Assert.False(ps.GetProperty("notifications").TryGetProperty("toolsListChanged", out _));
        Assert.Equal("subscriptions/listen", listen.Log.Method);
    }

    [Fact]
    public void Listen_without_a_notifications_object_is_32602()
    {
        using var doc = Json(_rig.Send(ModernBody("subscriptions/listen", "\"notifications\":[],"), ModernHttp("subscriptions/listen")));
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        using var doc2 = Json(_rig.Send(ModernBody("subscriptions/listen"), ModernHttp("subscriptions/listen")));
        Assert.Equal(-32602, doc2.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void Listen_with_no_matching_subscription_honors_nothing()
    {
        var outcome = _rig.Send(ModernBody("subscriptions/listen", "\"notifications\":{},"), Stdio);
        Assert.Empty(Assert.IsType<StartListen>(outcome).HonoredUris);
    }

    [Fact]
    public void Modern_cancelled_notification_cancels_the_listen_request()
    {
        const string json =
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"L1","_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}""";
        var cancel = Assert.IsType<CancelListen>(_rig.Send(json, Stdio));
        Assert.Equal("\"L1\"", Encoding.UTF8.GetString(cancel.RawId));
        const string intId = """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":7}}""";
        Assert.Equal("7", Encoding.UTF8.GetString(Assert.IsType<CancelListen>(_rig.Send(intId, Stdio)).RawId));
    }

    [Fact]
    public void Cancelled_without_a_usable_request_id_is_just_accepted()
    {
        const string json = """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{}}""";
        Assert.IsType<Accepted>(_rig.Send(json, Stdio));
    }

    // ---- legacy ----

    [Fact]
    public void Legacy_initialize_echoes_a_supported_version_and_sets_the_session()
    {
        var session = new LegacySession();
        var ctx = new McpRequestContext(TransportKind.Stdio, null, session);
        const string json =
            """{"jsonrpc":"2.0","id":0,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-code","version":"2.1"}}}""";
        var outcome = _rig.Send(json, ctx);
        using var doc = Json(outcome);
        var result = doc.RootElement.GetProperty("result");
        Assert.Equal("2025-06-18", result.GetProperty("protocolVersion").GetString());
        Assert.False(result.TryGetProperty("resultType", out _));
        Assert.False(result.TryGetProperty("ttlMs", out _));
        Assert.Equal("sysmon", result.GetProperty("serverInfo").GetProperty("name").GetString());
        Assert.Equal("9.9.9", result.GetProperty("serverInfo").GetProperty("version").GetString());
        Assert.Equal(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("logging").ValueKind);
        Assert.Contains("health tool", result.GetProperty("instructions").GetString(), StringComparison.Ordinal);
        Assert.Equal("2025-06-18", session.NegotiatedVersion);
        Assert.Equal("claude-code", outcome.Log.ClientName);
        Assert.Equal("2.1", outcome.Log.ClientVersion);
        Assert.Equal("2025-06-18", outcome.Log.Version);
        Assert.Equal(Era.Legacy, outcome.Log.Era);
    }

    [Theory]
    [InlineData("\"2099-01-01\"")]
    [InlineData("\"2026-07-28\"")]
    [InlineData("5")]
    [InlineData("null")]
    public void Legacy_initialize_falls_back_to_the_newest_legacy_version(string requested)
    {
        var json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":" + requested + "}}";
        var session = new LegacySession();
        using var doc = Json(_rig.Send(json, new McpRequestContext(TransportKind.Stdio, null, session)));
        Assert.Equal("2025-11-25", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.Equal("2025-11-25", session.NegotiatedVersion);
    }

    [Fact]
    public void Legacy_initialize_over_http_works_without_a_session()
    {
        const string json = """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}""";
        using var doc = Json(_rig.Send(json, LegacyHttp()));
        Assert.Equal("2025-03-26", doc.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("logging/setLevel")]
    public void Legacy_ping_and_set_level_return_empty_results(string method)
    {
        var json = "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"" + method + "\",\"params\":{\"level\":\"info\"}}";
        var reply = Assert.IsType<Reply>(_rig.Send(json, LegacyHttp("2025-11-25")));
        Assert.Equal(200, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Empty(doc.RootElement.GetProperty("result").EnumerateObject());
    }

    [Fact]
    public void Legacy_unknown_method_is_32601_with_http_200()
    {
        const string json = """{"jsonrpc":"2.0","id":1,"method":"prompts/list"}""";
        var reply = Assert.IsType<Reply>(_rig.Send(json, LegacyHttp("2025-11-25")));
        Assert.Equal(200, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void Legacy_tools_list_and_call_have_no_modern_fields_but_keep_structured_content()
    {
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        using var l = Json(_rig.Send(list, LegacyHttp("2025-11-25")));
        var lr = l.RootElement.GetProperty("result");
        Assert.False(lr.TryGetProperty("ttlMs", out _));
        Assert.False(lr.TryGetProperty("cacheScope", out _));
        Assert.False(lr.TryGetProperty("resultType", out _));
        Assert.Equal(12, lr.GetProperty("tools").GetArrayLength());
        Assert.True(lr.GetProperty("tools")[0].TryGetProperty("outputSchema", out _));

        const string call = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"memory"}}""";
        using var c = Json(_rig.Send(call, LegacyHttp("2025-11-25")));
        var cr = c.RootElement.GetProperty("result");
        Assert.False(cr.TryGetProperty("resultType", out _));
        Assert.True(cr.TryGetProperty("structuredContent", out _));
        Assert.False(cr.GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void Legacy_2025_03_26_has_no_output_schema_and_no_structured_content()
    {
        var ctx = LegacyHttp("2025-03-26");
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";
        using var l = Json(_rig.Send(list, ctx));
        foreach (var t in l.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray())
        {
            Assert.False(t.TryGetProperty("outputSchema", out _));
            Assert.True(t.TryGetProperty("inputSchema", out _));
        }

        // Also when 2025-03-26 is the default for a header-less request.
        const string call = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"load"}}""";
        foreach (var c in new[] { ctx, LegacyHttp() })
        {
            using var doc = Json(_rig.Send(call, c));
            var r = doc.RootElement.GetProperty("result");
            Assert.False(r.TryGetProperty("structuredContent", out _));
            Assert.Equal("text", r.GetProperty("content")[0].GetProperty("type").GetString());
            using var text = JsonDocument.Parse(r.GetProperty("content")[0].GetProperty("text").GetString()!);
        }
    }

    [Fact]
    public void Legacy_session_version_selects_the_revision_on_stdio()
    {
        var session = new LegacySession { NegotiatedVersion = "2025-03-26" };
        var ctx = new McpRequestContext(TransportKind.Stdio, null, session);
        const string call = """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"load"}}""";
        using var doc = Json(_rig.Send(call, ctx));
        Assert.False(doc.RootElement.GetProperty("result").TryGetProperty("structuredContent", out _));
    }

    [Fact]
    public void Legacy_resources_list_and_read_have_no_cache_fields_and_unknown_is_32002()
    {
        var ctx = LegacyHttp("2025-11-25");
        using var l = Json(_rig.Send("""{"jsonrpc":"2.0","id":1,"method":"resources/list"}""", ctx));
        Assert.False(l.RootElement.GetProperty("result").TryGetProperty("ttlMs", out _));
        Assert.Equal(1, l.RootElement.GetProperty("result").GetProperty("resources").GetArrayLength());

        using var r = Json(_rig.Send(
            """{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"sysmon://health"}}""", ctx));
        var res = r.RootElement.GetProperty("result");
        Assert.False(res.TryGetProperty("ttlMs", out _));
        Assert.Equal("sysmon://health", res.GetProperty("contents")[0].GetProperty("uri").GetString());

        using var nf = Json(_rig.Send(
            """{"jsonrpc":"2.0","id":3,"method":"resources/read","params":{"uri":"sysmon://nope"}}""", ctx));
        Assert.Equal(-32002, nf.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public void Legacy_subscriptions_listen_is_not_a_legacy_method()
    {
        const string json = """{"jsonrpc":"2.0","id":1,"method":"subscriptions/listen","params":{"notifications":{}}}""";
        using var doc = Json(_rig.Send(json, LegacyHttp("2025-11-25")));
        Assert.Equal(-32601, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    // ---- generic ----

    [Fact]
    public void Batch_is_400_invalid_request_in_both_eras()
    {
        foreach (var ctx in new[] { ModernHttp("tools/list"), LegacyHttp("2025-11-25") })
        {
            var reply = Assert.IsType<Reply>(_rig.Send("""[{"jsonrpc":"2.0","id":1,"method":"tools/list"}]""", ctx));
            Assert.Equal(400, reply.HttpStatus);
            using var doc = JsonDocument.Parse(reply.Body);
            Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("id").ValueKind);
        }
    }

    [Fact]
    public void Parse_error_is_400_32700_with_null_id()
    {
        var reply = Assert.IsType<Reply>(_rig.Send("{not json", LegacyHttp()));
        Assert.Equal(400, reply.HttpStatus);
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32700, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("id").ValueKind);
        Assert.Equal(-32700, reply.Log.ErrorCode);
    }

    [Fact]
    public void Request_with_a_bad_id_is_invalid_request_with_null_id()
    {
        var reply = Assert.IsType<Reply>(_rig.Send("""{"jsonrpc":"2.0","id":null,"method":"tools/list"}""", Stdio));
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32600, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("id").ValueKind);
    }

    [Fact]
    public void Non_object_params_echo_the_id_with_32602()
    {
        var reply = Assert.IsType<Reply>(_rig.Send("""{"jsonrpc":"2.0","id":8,"method":"tools/list","params":[]}""", Stdio));
        using var doc = JsonDocument.Parse(reply.Body);
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(8, doc.RootElement.GetProperty("id").GetInt32());
    }

    [Fact]
    public void Notifications_are_accepted_without_validation()
    {
        Assert.IsType<Accepted>(_rig.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", LegacyHttp("2025-11-25")));
        // No headers at all on a notification that carries modern _meta: still accepted.
        const string modern =
            """{"jsonrpc":"2.0","method":"notifications/roots/list_changed","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}""";
        Assert.IsType<Accepted>(_rig.Send(modern, new McpRequestContext(TransportKind.Http, new Dictionary<string, string>())));
    }

    [Fact]
    public void A_legacy_session_treats_cancelled_as_an_ordinary_notification()
    {
        var ctx = new McpRequestContext(TransportKind.Stdio, null, new LegacySession { NegotiatedVersion = "2025-11-25" });
        const string json = """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""";
        Assert.IsType<Accepted>(_rig.Send(json, ctx));
    }

    [Fact]
    public void A_response_object_is_accepted()
    {
        Assert.IsType<Accepted>(_rig.Send("""{"jsonrpc":"2.0","id":1,"result":{}}""", Stdio));
        Assert.IsType<Accepted>(_rig.Send("""{"jsonrpc":"2.0","id":1,"error":{"code":1,"message":"x"}}""", Stdio));
    }

    [Fact]
    public void Tool_that_throws_becomes_is_error_not_a_crash()
    {
        using var rig = new TestRig(extraTool: new ThrowingTool());
        using var doc = rig.CallTool("boom");
        var r = doc.RootElement.GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Equal("kaboom", r.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(r.TryGetProperty("structuredContent", out _));
    }

    [Fact]
    public void Tool_error_result_is_is_error_with_the_message_only()
    {
        using var rig = new TestRig();
        using var doc = rig.CallTool("peaks");
        var r = doc.RootElement.GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Equal("monitor not running (peaks are recorded only in server mode)",
            r.GetProperty("content")[0].GetProperty("text").GetString());
        Assert.False(r.TryGetProperty("structuredContent", out _));
        Assert.Equal("complete", r.GetProperty("resultType").GetString());
    }

    [Fact]
    public void Tool_arguments_must_be_an_object()
    {
        var body = ModernBody("tools/call", "\"name\":\"health\",\"arguments\":[1],");
        using var doc = Json(_rig.Send(body, ModernHttp("tools/call", "health")));
        Assert.Equal(-32602, doc.RootElement.GetProperty("error").GetProperty("code").GetInt32());
    }

    // ---- RequestLog ----

    [Fact]
    public void Request_log_has_era_version_method_and_client_for_a_modern_request()
    {
        var body = ModernBody("tools/list", clientInfo: "{\"name\":\"copilot\",\"version\":\"1.2.3\"}");
        var log = _rig.Send(body, ModernHttp("tools/list")).Log;
        Assert.Equal(new RequestLog(Era.Modern, M, "tools/list", "copilot", "1.2.3", null), log);
    }

    [Fact]
    public void A_long_client_name_is_cut_because_an_open_stream_keeps_it()
    {
        var info = $$"""{"name":"{{new string('n', 5000)}}","version":"{{new string('v', 5000)}}"}""";
        var log = _rig.Send(ModernBody("tools/list", clientInfo: info), ModernHttp("tools/list")).Log;
        Assert.Equal(201, log.ClientName!.Length);
        Assert.Equal(201, log.ClientVersion!.Length);

        // The log line still marks the cut, also without a version behind the name.
        var text = new StringWriter();
        new Log(text, LogLevel.Info).Request("tcp", "POST", "/mcp", null, log with { ClientVersion = null }, 200, TimeSpan.Zero);
        Assert.Contains($" client={new string('n', 200)}... ", text.ToString());
    }

    [Fact]
    public void Request_log_has_the_error_code_for_failures_and_null_era_for_selection_errors()
    {
        var ctx = new McpRequestContext(TransportKind.Http, new Dictionary<string, string>());
        var log = _rig.Send(ModernBody("tools/list"), ctx).Log;
        Assert.Null(log.Era);
        Assert.Equal("tools/list", log.Method);
        Assert.Equal(-32020, log.ErrorCode);

        var nf = _rig.Send(ModernBody("ping"), Stdio).Log;
        Assert.Equal(Era.Modern, nf.Era);
        Assert.Equal(-32601, nf.ErrorCode);
    }

    [Fact]
    public void Request_log_for_legacy_uses_the_header_version()
    {
        var log = _rig.Send("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", LegacyHttp("2025-06-18")).Log;
        Assert.Equal(Era.Legacy, log.Era);
        Assert.Equal("2025-06-18", log.Version);
        Assert.Null(log.ClientName);
    }

    [Fact]
    public void Request_log_covers_accepted_and_invalid_outcomes()
    {
        var accepted = _rig.Send("""{"jsonrpc":"2.0","method":"notifications/initialized"}""", Stdio).Log;
        Assert.Equal("notifications/initialized", accepted.Method);
        Assert.Null(accepted.ErrorCode);
        Assert.Equal(-32700, _rig.Send("{", Stdio).Log.ErrorCode);
    }

    private sealed class ThrowingTool : ITool
    {
        public string Name => "boom";
        public string Title => "Boom";
        public string Description => "always throws";
        public string InputSchema => Schemas.NoArgs;
        public string OutputSchema => Schemas.NoArgs;
        public ToolResult Run(JsonElement? args) => throw new InvalidOperationException("kaboom");
    }
}
