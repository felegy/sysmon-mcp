using System.Text.Json;

namespace SysMon.Protocol;

public abstract record EraDecision;

public sealed record EraOk(Era Era, string Version) : EraDecision;

/// <param name="WriteData">Writes the error's "data" value, or null for no data.</param>
public sealed record EraFail(int Code, string Message, Action<Utf8JsonWriter>? WriteData = null) : EraDecision;

public static class EraSelector
{
    public const string MetaVersionKey = "io.modelcontextprotocol/protocolVersion";

    private const string HVersion = "MCP-Protocol-Version";
    private const string HMethod = "Mcp-Method";
    private const string HName = "Mcp-Name";

    public static EraDecision Select(JsonRpcMessage msg, McpRequestContext ctx)
    {
        var (method, parameters, isRequest) = msg switch
        {
            JsonRpcRequest r => (r.Method, r.Params, true),
            JsonRpcNotification n => (n.Method, n.Params, false),
            _ => ((string?)null, (JsonElement?)null, false),
        };

        var http = ctx.Transport == TransportKind.Http;
        var headerVersion = http ? ctx.Header("mcp-protocol-version") : null;

        string? metaVersion = null;
        if (parameters is { } p
            && p.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && meta.TryGetProperty(MetaVersionKey, out var mv))
        {
            if (mv.ValueKind != JsonValueKind.String)
                return new EraFail(McpErrors.InvalidParams, $"_meta {MetaVersionKey} must be a string");
            metaVersion = mv.GetString();
        }

        // 1. Modern request.
        if (metaVersion is not null)
        {
            if (http)
            {
                var headerFail = ValidateHeaders(ctx, headerVersion, metaVersion, method, parameters, isRequest);
                if (headerFail is not null) return headerFail;
            }

            return metaVersion == ProtocolVersions.Modern
                ? new EraOk(Era.Modern, metaVersion)
                : Unsupported(metaVersion);
        }

        // 2. Modern header without the modern _meta.
        if (headerVersion == ProtocolVersions.Modern)
            return new EraFail(McpErrors.HeaderMismatch,
                $"MCP-Protocol-Version {ProtocolVersions.Modern} requires _meta {MetaVersionKey}");

        // 3. Legacy.
        if (headerVersion is not null && !ProtocolVersions.IsLegacy(headerVersion))
            return Unsupported(headerVersion);

        return new EraOk(Era.Legacy,
            headerVersion ?? ctx.Session?.NegotiatedVersion ?? ProtocolVersions.LegacyDefault);
    }

    private static EraFail? ValidateHeaders(
        McpRequestContext ctx, string? headerVersion, string metaVersion, string? method, JsonElement? parameters,
        bool isRequest)
    {
        if (headerVersion is null) return Missing(HVersion);
        if (headerVersion != metaVersion) return Mismatch(HVersion, headerVersion, metaVersion);

        // The spec defines no header rules for notifications.
        if (!isRequest) return null;

        var headerMethod = ctx.Header("mcp-method");
        if (headerMethod is null) return Missing(HMethod);
        if (headerMethod != method) return Mismatch(HMethod, headerMethod, method ?? "");

        var bodyKey = method switch
        {
            "tools/call" => "name",
            "resources/read" => "uri",
            _ => null,
        };
        if (bodyKey is null) return null;

        var rawName = ctx.Header("mcp-name");
        if (rawName is null) return Missing(HName);
        var headerName = HeaderValues.Decode(rawName);
        if (headerName is null)
            return new EraFail(McpErrors.HeaderMismatch, $"Header mismatch: {HName} header is not valid base64");

        // A body value that is absent or not a string is left to the method handler (-32602).
        if (parameters is { } p && p.TryGetProperty(bodyKey, out var v) && v.ValueKind == JsonValueKind.String
            && headerName != v.GetString())
            return Mismatch(HName, headerName, v.GetString()!);

        return null;
    }

    private static EraFail Missing(string header) =>
        new(McpErrors.HeaderMismatch, $"Header mismatch: {header} header is missing");

    private static EraFail Mismatch(string header, string headerValue, string bodyValue) =>
        new(McpErrors.HeaderMismatch,
            $"Header mismatch: {header} header value '{Quote.Cut(headerValue)}' does not match body value '{Quote.Cut(bodyValue)}'");

    private static EraFail Unsupported(string requested) =>
        new(McpErrors.UnsupportedProtocolVersion, "Unsupported protocol version", w =>
        {
            w.WriteStartObject();
            w.WriteStartArray("supported");
            foreach (var v in ProtocolVersions.All) w.WriteStringValue(v);
            w.WriteEndArray();
            w.WriteString("requested", Quote.Cut(requested));
            w.WriteEndObject();
        });
}
