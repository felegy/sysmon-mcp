using System.Text;
using System.Text.Json;
using SysMon.Protocol.Tools;

namespace SysMon.Protocol;

/// <summary>
/// The transport-independent MCP dispatcher: bytes of one JSON-RPC message in, an <see cref="McpOutcome"/> out.
/// No sockets, no I/O. Thread-safe as long as the injected services are.
/// </summary>
public sealed class McpServer(ToolRegistry tools, HealthService health, string serverVersion)
{
    public const string HealthUri = "sysmon://health";
    public const string ServerName = "sysmon";

    public const string Instructions =
        "Before starting heavy parallel work (many containers, parallel builds/tests), call the health tool. "
        + "If the status is warn, reduce parallelism; if critical, stop starting new work and wait until it is ok.";

    private const int ListTtlMs = 3_600_000;
    private const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";
    private const string ClientInfoKey = "io.modelcontextprotocol/clientInfo";

    private abstract record MethodResult;

    private sealed record Success(Action<Utf8JsonWriter> Members) : MethodResult;

    private sealed record Failure(int Code, string Message, Action<Utf8JsonWriter>? Data = null) : MethodResult;

    private sealed record Listen(IReadOnlyList<string> Honored) : MethodResult;

    public McpOutcome Handle(ReadOnlyMemory<byte> body, McpRequestContext ctx)
    {
        // The message owns the JsonDocument behind Params; it lives until the reply is fully built.
        using var msg = JsonRpc.Parse(body);
        try
        {
            return msg switch
            {
                JsonRpcInvalid i => ErrorReply(i.RawId, i.ErrorCode, i.Message, null, null, ctx, RequestLog.Empty),
                JsonRpcResponse => new Accepted(RequestLog.Empty),
                JsonRpcNotification n => HandleNotification(n, ctx),
                JsonRpcRequest r => HandleRequest(r, ctx),
                _ => new Accepted(RequestLog.Empty),
            };
        }
        catch (Exception e)
        {
            // Last line of defence: a bug here must never crash the connection or the process.
            var id = (msg as JsonRpcRequest)?.RawId;
            var method = msg switch { JsonRpcRequest r => r.Method, JsonRpcNotification n => n.Method, _ => null };
            return ErrorReply(id, McpErrors.InternalError, "Internal error: " + e.Message, null, null, ctx,
                RequestLog.Empty with { Method = method });
        }
    }

    // ---- notifications -------------------------------------------------------------------------------------

    private static McpOutcome HandleNotification(JsonRpcNotification n, McpRequestContext ctx)
    {
        // Notifications are never era-validated beyond parsing. notifications/cancelled ends a modern listen
        // request; once a legacy session has negotiated a version it is an ordinary notification.
        if (n.Method == "notifications/cancelled" && ctx.Session?.NegotiatedVersion is null
            && n.Params is { } p && p.TryGetProperty("requestId", out var id)
            && JsonRpc.RawIdOf(id) is { } rawId)
        {
            return new CancelListen(rawId, LogOf(Era.Modern, ProtocolVersions.Modern, n.Method, n.Params, null));
        }

        return new Accepted(LogOf(null, null, n.Method, n.Params, null));
    }

    // ---- requests ------------------------------------------------------------------------------------------

    private McpOutcome HandleRequest(JsonRpcRequest r, McpRequestContext ctx)
    {
        var decision = EraSelector.Select(r, ctx);
        if (decision is EraFail f)
            return ErrorReply(r.RawId, f.Code, f.Message, f.WriteData, null, ctx, LogOf(null, null, r.Method, r.Params, f.Code));

        var ok = (EraOk)decision;
        var version = ok.Version;
        var result = ok.Era == Era.Modern
            ? DispatchModern(r)
            : DispatchLegacy(r, ctx, ref version);

        switch (result)
        {
            case Failure fail:
                return ErrorReply(r.RawId, fail.Code, fail.Message, fail.Data, ok.Era, ctx,
                    LogOf(ok.Era, version, r.Method, r.Params, fail.Code));
            case Listen listen:
                return new StartListen(r.RawId, ok.Era, listen.Honored, Messages.ListenAck(r.RawId, listen.Honored),
                    LogOf(ok.Era, version, r.Method, r.Params, null));
            case Success success:
                return new Reply(200, ResultBody(r.RawId, ok.Era, success.Members),
                    LogOf(ok.Era, version, r.Method, r.Params, null));
            default:
                throw new InvalidOperationException("unreachable");
        }
    }

    private MethodResult DispatchModern(JsonRpcRequest r) => r.Method switch
    {
        "server/discover" => Discover(),
        "tools/list" => ToolsList(includeOutputSchema: true, modern: true),
        "tools/call" => ToolsCall(r.Params, structured: true),
        "resources/list" => ResourcesList(modern: true),
        "resources/read" => ResourcesRead(r.Params, modern: true),
        "subscriptions/listen" => SubscriptionsListen(r.Params),
        _ => NotFound(r.Method),
    };

    private MethodResult DispatchLegacy(JsonRpcRequest r, McpRequestContext ctx, ref string version)
    {
        switch (r.Method)
        {
            case "initialize":
                version = Negotiate(r.Params);
                if (ctx.Session is { } session) session.NegotiatedVersion = version;
                return Initialize(version);
            case "ping" or "logging/setLevel":
                return new Success(static _ => { });
        }

        // 2025-03-26 has neither outputSchema nor structuredContent.
        var rich = version != "2025-03-26";
        return r.Method switch
        {
            "tools/list" => ToolsList(rich, modern: false),
            "tools/call" => ToolsCall(r.Params, structured: rich),
            "resources/list" => ResourcesList(modern: false),
            "resources/read" => ResourcesRead(r.Params, modern: false),
            _ => NotFound(r.Method),
        };
    }

    private static Failure NotFound(string method) => new(McpErrors.MethodNotFound, $"Method not found: {Quote.Cut(method)}");

    // ---- method handlers -----------------------------------------------------------------------------------

    private static Success Discover() => new(w =>
    {
        w.WriteStartArray("supportedVersions");
        foreach (var v in ProtocolVersions.All) w.WriteStringValue(v);
        w.WriteEndArray();
        w.WriteStartObject("capabilities");
        w.WriteStartObject("tools");
        w.WriteEndObject();
        // The 2026-07-28 ServerCapabilities has no "subscriptions" key. resources.subscribe ("supports subscribing
        // to resource updates") is the closest match for subscriptions/listen on sysmon://health. Modern only: the
        // legacy initialize result keeps resources: {} because legacy resources/subscribe is not implemented.
        w.WriteStartObject("resources");
        w.WriteBoolean("subscribe", true);
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteString("instructions", Instructions);
        WriteCache(w, ListTtlMs);
    });

    private static string Negotiate(JsonElement? p)
    {
        if (p is { } pp && pp.TryGetProperty("protocolVersion", out var v) && v.ValueKind == JsonValueKind.String
            && v.GetString() is { } requested && ProtocolVersions.IsLegacy(requested))
            return requested;
        return ProtocolVersions.Legacy[0];
    }

    private Success Initialize(string version) => new(w =>
    {
        w.WriteString("protocolVersion", version);
        w.WriteStartObject("capabilities");
        w.WriteStartObject("tools");
        w.WriteEndObject();
        w.WriteStartObject("resources");
        w.WriteEndObject();
        w.WriteStartObject("logging");
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteStartObject("serverInfo");
        w.WriteString("name", ServerName);
        w.WriteString("version", serverVersion);
        w.WriteEndObject();
        w.WriteString("instructions", Instructions);
    });

    private Success ToolsList(bool includeOutputSchema, bool modern) => new(w =>
    {
        w.WriteStartArray("tools");
        foreach (var t in tools.Listed)
        {
            w.WriteStartObject();
            w.WriteString("name", t.Name);
            w.WriteString("title", t.Title);
            w.WriteString("description", t.Description);
            w.WritePropertyName("inputSchema");
            w.WriteRawValue(t.InputSchema, skipInputValidation: true);
            if (includeOutputSchema)
            {
                w.WritePropertyName("outputSchema");
                w.WriteRawValue(t.OutputSchema, skipInputValidation: true);
            }
            w.WriteStartObject("annotations");
            w.WriteBoolean("readOnlyHint", true);
            w.WriteBoolean("destructiveHint", false);
            w.WriteBoolean("idempotentHint", true);
            w.WriteBoolean("openWorldHint", false);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (modern) WriteCache(w, ListTtlMs);
    });

    private MethodResult ToolsCall(JsonElement? p, bool structured)
    {
        if (p is not { } pp || !pp.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String)
            return new Failure(McpErrors.InvalidParams, "Invalid params: name must be a string");
        var name = nameEl.GetString()!;

        JsonElement? args = null;
        if (pp.TryGetProperty("arguments", out var a) && a.ValueKind != JsonValueKind.Null)
        {
            if (a.ValueKind != JsonValueKind.Object)
                return new Failure(McpErrors.InvalidParams, "Invalid params: arguments must be an object");
            args = a;
        }

        var tool = tools.Find(name);
        if (tool is null) return new Failure(McpErrors.InvalidParams, $"Unknown tool: {Quote.Cut(name)}");

        byte[]? json = null;
        string? error = null;
        try
        {
            switch (tool.Run(args))
            {
                case ToolOk ok:
                    json = JsonOut.Write(ok.Write);
                    break;
                case ToolError e:
                    error = e.Message;
                    break;
            }
        }
        catch (Exception e)
        {
            // A tool failure is a tool error, never a protocol error or a crash.
            json = null;
            error = string.IsNullOrEmpty(e.Message) ? "tool failed" : e.Message;
        }

        return new Success(w =>
        {
            w.WriteStartArray("content");
            w.WriteStartObject();
            w.WriteString("type", "text");
            w.WriteString("text", json is null ? error ?? "tool failed" : Encoding.UTF8.GetString(json));
            w.WriteEndObject();
            w.WriteEndArray();
            if (json is not null && structured)
            {
                w.WritePropertyName("structuredContent");
                w.WriteRawValue(json, skipInputValidation: true);
            }
            w.WriteBoolean("isError", json is null);
        });
    }

    private static Success ResourcesList(bool modern) => new(w =>
    {
        w.WriteStartArray("resources");
        w.WriteStartObject();
        w.WriteString("uri", HealthUri);
        w.WriteString("name", "health");
        w.WriteString("title", "System health");
        w.WriteString("description", "Current memory health of this machine (same payload as the health tool).");
        w.WriteString("mimeType", "application/json");
        w.WriteEndObject();
        w.WriteEndArray();
        if (modern) WriteCache(w, ListTtlMs);
    });

    private MethodResult ResourcesRead(JsonElement? p, bool modern)
    {
        if (p is not { } pp || !pp.TryGetProperty("uri", out var uriEl) || uriEl.ValueKind != JsonValueKind.String)
            return new Failure(McpErrors.InvalidParams, "Invalid params: uri must be a string");
        var uri = uriEl.GetString()!;

        if (uri != HealthUri)
        {
            return new Failure(
                modern ? McpErrors.InvalidParams : McpErrors.LegacyResourceNotFound,
                $"Resource not found: {Quote.Cut(uri)}",
                w =>
                {
                    w.WriteStartObject();
                    w.WriteString("uri", Quote.Cut(uri));
                    w.WriteEndObject();
                });
        }

        var text = Encoding.UTF8.GetString(JsonOut.Write(health.WriteHealthCompact));
        return new Success(w =>
        {
            w.WriteStartArray("contents");
            w.WriteStartObject();
            w.WriteString("uri", HealthUri);
            w.WriteString("mimeType", "application/json");
            w.WriteString("text", text);
            w.WriteEndObject();
            w.WriteEndArray();
            if (modern) WriteCache(w, 0);
        });
    }

    private static MethodResult SubscriptionsListen(JsonElement? p)
    {
        if (p is not { } pp || !pp.TryGetProperty("notifications", out var n) || n.ValueKind != JsonValueKind.Object)
            return new Failure(McpErrors.InvalidParams, "Invalid params: notifications must be an object");

        // List-changed flags are never honored: the tool and resource lists are static.
        var honored = new List<string>();
        if (n.TryGetProperty("resourceSubscriptions", out var subs))
        {
            if (subs.ValueKind != JsonValueKind.Array)
                return new Failure(McpErrors.InvalidParams, "Invalid params: resourceSubscriptions must be an array");
            foreach (var s in subs.EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && s.GetString() == HealthUri && !honored.Contains(HealthUri))
                    honored.Add(HealthUri);
        }
        return new Listen(honored);
    }

    private static void WriteCache(Utf8JsonWriter w, int ttlMs)
    {
        w.WriteNumber("ttlMs", ttlMs);
        w.WriteString("cacheScope", "public");
    }

    // ---- envelopes -----------------------------------------------------------------------------------------

    private byte[] ResultBody(byte[] rawId, Era era, Action<Utf8JsonWriter> members) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WritePropertyName("id");
        w.WriteRawValue(rawId, skipInputValidation: true);
        w.WriteStartObject("result");
        if (era == Era.Modern) w.WriteString("resultType", "complete");
        members(w);
        if (era == Era.Modern)
        {
            w.WriteStartObject("_meta");
            w.WriteStartObject(ServerInfoKey);
            w.WriteString("name", ServerName);
            w.WriteString("version", serverVersion);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WriteEndObject();
    });

    private static Reply ErrorReply(
        byte[]? rawId, int code, string message, Action<Utf8JsonWriter>? data, Era? era, McpRequestContext ctx,
        RequestLog log)
    {
        var body = JsonOut.Write(w =>
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            if (rawId is null)
            {
                w.WriteNull("id");
            }
            else
            {
                w.WritePropertyName("id");
                w.WriteRawValue(rawId, skipInputValidation: true);
            }
            w.WriteStartObject("error");
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            if (data is not null)
            {
                w.WritePropertyName("data");
                data(w);
            }
            w.WriteEndObject();
            w.WriteEndObject();
        });
        return new Reply(McpErrors.HttpStatus(code, era, ctx.Transport), body, log with { ErrorCode = code });
    }

    // ---- diagnostics ---------------------------------------------------------------------------------------

    private static RequestLog LogOf(Era? era, string? version, string? method, JsonElement? p, int? errorCode)
    {
        string? name = null, clientVersion = null;
        if (p is { } pp)
        {
            JsonElement info = default;
            var found = pp.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
                && meta.TryGetProperty(ClientInfoKey, out info);
            if (!found && method == "initialize") found = pp.TryGetProperty("clientInfo", out info);
            if (found && info.ValueKind == JsonValueKind.Object)
            {
                name = Cut(Str(info, "name"));
                clientVersion = Cut(Str(info, "version"));
            }
        }
        return new RequestLog(era, version, method, name, clientVersion, errorCode);
    }

    // An open stream keeps these texts, and a request may be 64 KiB long. The log shows 200 characters; one more lets it mark the cut.
    private const int MaxClientLength = 201;

    private static string? Cut(string? text) => text is { Length: > MaxClientLength } ? text[..MaxClientLength] : text;

    private static string? Str(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
