using System.Buffers;
using System.Text;
using System.Text.Json;
using SysMon.Protocol;

namespace SysMon.Tests.Protocol;

public sealed class EraSelectorTests
{
    private const string M = "2026-07-28";

    private static JsonRpcMessage Parse(string json) => JsonRpc.Parse(Encoding.UTF8.GetBytes(json));

    private static string Modern(string method, string extraParams = "", string version = M) =>
        "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":{" + extraParams
        + "\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"" + version + "\"}}}";

    private static McpRequestContext Http(params (string Key, string Value)[] headers) =>
        new(TransportKind.Http, headers.ToDictionary(h => h.Key, h => h.Value));

    private static readonly McpRequestContext Stdio = new(TransportKind.Stdio);

    private static EraDecision Select(string json, McpRequestContext ctx)
    {
        using var msg = Parse(json);
        return EraSelector.Select(msg, ctx);
    }

    private static EraFail Fail(EraDecision d) => Assert.IsType<EraFail>(d);

    private static string DataJson(EraFail f)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer)) f.WriteData!(w);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    [Fact]
    public void Modern_http_with_all_headers_is_modern()
    {
        var d = Select(Modern("tools/list"), Http(("mcp-protocol-version", M), ("mcp-method", "tools/list")));
        Assert.Equal(new EraOk(Era.Modern, M), d);
    }

    [Fact]
    public void Modern_over_stdio_needs_no_headers()
    {
        Assert.Equal(new EraOk(Era.Modern, M), Select(Modern("tools/call", "\"name\":\"health\","), Stdio));
    }

    [Fact]
    public void Header_names_are_case_insensitive_even_if_the_dictionary_is_not()
    {
        var d = Select(Modern("tools/list"), Http(("MCP-PROTOCOL-VERSION", M), ("MCP-Method", "tools/list")));
        Assert.IsType<EraOk>(d);
    }

    [Fact]
    public void Missing_protocol_version_header_is_header_mismatch()
    {
        var f = Fail(Select(Modern("tools/list"), Http(("mcp-method", "tools/list"))));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
        Assert.Equal("Header mismatch: MCP-Protocol-Version header is missing", f.Message);
        Assert.Null(f.WriteData);
    }

    [Fact]
    public void Different_protocol_version_header_is_header_mismatch()
    {
        var f = Fail(Select(Modern("tools/list"), Http(("mcp-protocol-version", "2025-11-25"), ("mcp-method", "tools/list"))));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
        Assert.Equal(
            "Header mismatch: MCP-Protocol-Version header value '2025-11-25' does not match body value '2026-07-28'",
            f.Message);
    }

    [Fact]
    public void Missing_method_header_on_a_request_is_header_mismatch()
    {
        var f = Fail(Select(Modern("tools/list"), Http(("mcp-protocol-version", M))));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
        Assert.Equal("Header mismatch: Mcp-Method header is missing", f.Message);
    }

    [Fact]
    public void Wrong_method_header_is_header_mismatch()
    {
        var f = Fail(Select(Modern("tools/list"), Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"))));
        Assert.Equal("Header mismatch: Mcp-Method header value 'tools/call' does not match body value 'tools/list'", f.Message);
    }

    [Fact]
    public void Notification_needs_no_method_header_but_still_the_version_header()
    {
        const string json =
            """{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1,"_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"}}}""";
        Assert.IsType<EraOk>(Select(json, Http(("mcp-protocol-version", M))));
        Assert.Equal(McpErrors.HeaderMismatch, Fail(Select(json, Http())).Code);
    }

    [Fact]
    public void Tools_call_requires_a_matching_name_header()
    {
        var body = Modern("tools/call", "\"name\":\"health\",");
        var ok = Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"), ("mcp-name", "health"));
        Assert.IsType<EraOk>(Select(body, ok));

        var missing = Fail(Select(body, Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"))));
        Assert.Equal("Header mismatch: Mcp-Name header is missing", missing.Message);

        var wrong = Fail(Select(body, Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"), ("mcp-name", "memory"))));
        Assert.Equal("Header mismatch: Mcp-Name header value 'memory' does not match body value 'health'", wrong.Message);
    }

    [Fact]
    public void Name_header_is_decoded_from_the_base64_sentinel_before_comparing()
    {
        var body = Modern("tools/call", "\"name\":\"Hello, 世界\",");
        var ctx = Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"), ("mcp-name", "=?base64?SGVsbG8sIOS4lueVjA==?="));
        Assert.IsType<EraOk>(Select(body, ctx));
    }

    [Fact]
    public void Invalid_base64_name_header_is_header_mismatch()
    {
        var body = Modern("tools/call", "\"name\":\"x\",");
        var f = Fail(Select(body, Http(("mcp-protocol-version", M), ("mcp-method", "tools/call"), ("mcp-name", "=?base64?!!?="))));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
    }

    [Fact]
    public void Resources_read_is_checked_against_uri()
    {
        var body = Modern("resources/read", "\"uri\":\"sysmon://health\",");
        var h = new[] { ("mcp-protocol-version", M), ("mcp-method", "resources/read") };
        Assert.IsType<EraOk>(Select(body, Http([.. h, ("mcp-name", "sysmon://health")])));
        var f = Fail(Select(body, Http([.. h, ("mcp-name", "sysmon://other")])));
        Assert.Equal("Header mismatch: Mcp-Name header value 'sysmon://other' does not match body value 'sysmon://health'", f.Message);
    }

    [Fact]
    public void Other_methods_do_not_need_a_name_header()
    {
        Assert.IsType<EraOk>(Select(Modern("resources/list"), Http(("mcp-protocol-version", M), ("mcp-method", "resources/list"))));
    }

    [Fact]
    public void Header_checks_come_before_the_version_check()
    {
        // Unsupported meta version AND a missing header: the header error wins (rule 1a before 1b).
        var f = Fail(Select(Modern("tools/list", version: "2099-01-01"), Http()));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
    }

    [Fact]
    public void Unsupported_meta_version_is_32022_with_supported_and_requested()
    {
        var f = Fail(Select(Modern("tools/list", version: "2099-01-01"),
            Http(("mcp-protocol-version", "2099-01-01"), ("mcp-method", "tools/list"))));
        Assert.Equal(McpErrors.UnsupportedProtocolVersion, f.Code);
        Assert.Equal("Unsupported protocol version", f.Message);
        using var data = JsonDocument.Parse(DataJson(f));
        Assert.Equal("2099-01-01", data.RootElement.GetProperty("requested").GetString());
        Assert.Equal(ProtocolVersions.All, data.RootElement.GetProperty("supported").EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public void Unsupported_meta_version_over_stdio_is_32022_without_headers()
    {
        Assert.Equal(McpErrors.UnsupportedProtocolVersion, Fail(Select(Modern("tools/list", version: "1999-01-01"), Stdio)).Code);
    }

    [Fact]
    public void Legacy_meta_version_in_meta_is_unsupported_for_the_modern_shape()
    {
        // A legacy version number in the modern _meta key is not a modern request.
        Assert.Equal(McpErrors.UnsupportedProtocolVersion, Fail(Select(Modern("tools/list", version: "2025-11-25"), Stdio)).Code);
    }

    [Fact]
    public void Non_string_meta_version_is_invalid_params()
    {
        const string json = """{"id":1,"method":"tools/list","params":{"_meta":{"io.modelcontextprotocol/protocolVersion":5}}}""";
        Assert.Equal(McpErrors.InvalidParams, Fail(Select(json, Stdio)).Code);
    }

    [Fact]
    public void Modern_header_without_meta_is_header_mismatch()
    {
        var f = Fail(Select("""{"id":1,"method":"tools/list"}""", Http(("mcp-protocol-version", M))));
        Assert.Equal(McpErrors.HeaderMismatch, f.Code);
        Assert.Equal("MCP-Protocol-Version 2026-07-28 requires _meta io.modelcontextprotocol/protocolVersion", f.Message);
    }

    [Fact]
    public void Legacy_http_uses_the_header_version()
    {
        var d = Select("""{"id":1,"method":"tools/list"}""", Http(("mcp-protocol-version", "2025-06-18")));
        Assert.Equal(new EraOk(Era.Legacy, "2025-06-18"), d);
    }

    [Fact]
    public void Legacy_http_without_header_defaults_to_2025_03_26()
    {
        Assert.Equal(new EraOk(Era.Legacy, "2025-03-26"), Select("""{"id":1,"method":"initialize"}""", Http()));
    }

    [Fact]
    public void Legacy_http_with_unknown_header_version_is_32022()
    {
        var f = Fail(Select("""{"id":1,"method":"tools/list"}""", Http(("mcp-protocol-version", "2024-11-05"))));
        Assert.Equal(McpErrors.UnsupportedProtocolVersion, f.Code);
        using var data = JsonDocument.Parse(DataJson(f));
        Assert.Equal("2024-11-05", data.RootElement.GetProperty("requested").GetString());
    }

    [Fact]
    public void Legacy_stdio_uses_the_session_version_then_the_default()
    {
        var session = new LegacySession();
        var ctx = new McpRequestContext(TransportKind.Stdio, null, session);
        const string json = """{"id":1,"method":"tools/list"}""";
        Assert.Equal(new EraOk(Era.Legacy, "2025-03-26"), Select(json, ctx));
        session.NegotiatedVersion = "2025-11-25";
        Assert.Equal(new EraOk(Era.Legacy, "2025-11-25"), Select(json, ctx));
    }

    [Fact]
    public void Header_version_beats_the_session_version()
    {
        var ctx = new McpRequestContext(TransportKind.Http,
            new Dictionary<string, string> { ["mcp-protocol-version"] = "2025-06-18" },
            new LegacySession { NegotiatedVersion = "2025-11-25" });
        Assert.Equal(new EraOk(Era.Legacy, "2025-06-18"), Select("""{"id":1,"method":"tools/list"}""", ctx));
    }

    [Fact]
    public void Numeric_and_string_ids_do_not_matter_to_selection()
    {
        Assert.IsType<EraOk>(Select("""{"id":"abc","method":"tools/list"}""", Stdio));
        Assert.IsType<EraOk>(Select("""{"id":7,"method":"tools/list"}""", Stdio));
    }

    [Fact]
    public void Http_status_mapping_follows_the_spec()
    {
        Assert.Equal(400, McpErrors.HttpStatus(McpErrors.ParseError, null, TransportKind.Http));
        Assert.Equal(400, McpErrors.HttpStatus(McpErrors.InvalidRequest, Era.Legacy, TransportKind.Http));
        Assert.Equal(400, McpErrors.HttpStatus(McpErrors.HeaderMismatch, Era.Modern, TransportKind.Http));
        Assert.Equal(400, McpErrors.HttpStatus(McpErrors.UnsupportedProtocolVersion, null, TransportKind.Http));
        Assert.Equal(404, McpErrors.HttpStatus(McpErrors.MethodNotFound, Era.Modern, TransportKind.Http));
        Assert.Equal(404, McpErrors.HttpStatus(McpErrors.MethodNotFound, null, TransportKind.Http));
        Assert.Equal(200, McpErrors.HttpStatus(McpErrors.MethodNotFound, Era.Legacy, TransportKind.Http));
        Assert.Equal(200, McpErrors.HttpStatus(McpErrors.InvalidParams, Era.Modern, TransportKind.Http));
        Assert.Equal(200, McpErrors.HttpStatus(McpErrors.InternalError, Era.Modern, TransportKind.Http));
        Assert.Equal(200, McpErrors.HttpStatus(McpErrors.ParseError, null, TransportKind.Stdio));
    }
}
