using System.Runtime.InteropServices;
using System.Text.Json;

namespace SysMon.Protocol;

/// <summary>
/// A parsed JSON-RPC message. It owns the JsonDocument that backs <c>Params</c>; the caller of
/// <see cref="JsonRpc.Parse"/> disposes the message once handling (including building the reply) is done.
/// </summary>
public abstract record JsonRpcMessage : IDisposable
{
    internal JsonDocument? Owner { get; init; }

    public void Dispose()
    {
        Owner?.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <param name="RawId">The id exactly as sent (a JSON string with quotes, or an integer), for echoing.</param>
public sealed record JsonRpcRequest(byte[] RawId, string Method, JsonElement? Params) : JsonRpcMessage;

public sealed record JsonRpcNotification(string Method, JsonElement? Params) : JsonRpcMessage;

/// <summary>A response object (result/error, no method). A server ignores these.</summary>
public sealed record JsonRpcResponse : JsonRpcMessage;

/// <param name="RawId">The request id when it was usable, so the error can echo it; otherwise null.</param>
public sealed record JsonRpcInvalid(int ErrorCode, string Message, byte[]? RawId = null) : JsonRpcMessage;

public static class JsonRpc
{
    /// <summary>The longest id as sent, quotes and escapes included. A subscription keeps its id as long as the stream is open.</summary>
    public const int MaxIdBytes = 256;

    /// <summary>Parses one JSON-RPC message. Never throws.</summary>
    public static JsonRpcMessage Parse(ReadOnlyMemory<byte> body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            return new JsonRpcInvalid(McpErrors.ParseError, "Parse error");
        }

        JsonRpcMessage result;
        try
        {
            result = Classify(doc.RootElement);
        }
        catch (InvalidOperationException)
        {
            // JsonDocument validates strings lazily: an unpaired surrogate escape ("\ud800") only fails when it is read.
            result = new JsonRpcInvalid(McpErrors.ParseError, "Parse error");
        }

        if (result is JsonRpcInvalid)
        {
            doc.Dispose();
            return result;
        }

        return result with { Owner = doc };
    }

    private static JsonRpcMessage Classify(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return new JsonRpcInvalid(McpErrors.InvalidRequest, "batch requests are not supported");
        if (root.ValueKind != JsonValueKind.Object)
            return new JsonRpcInvalid(McpErrors.InvalidRequest, "Invalid Request: expected a JSON object");

        var hasMethod = root.TryGetProperty("method", out var method);
        if (!hasMethod)
        {
            return root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)
                ? new JsonRpcResponse()
                : new JsonRpcInvalid(McpErrors.InvalidRequest, "Invalid Request: missing method");
        }

        if (method.ValueKind != JsonValueKind.String)
            return new JsonRpcInvalid(McpErrors.InvalidRequest, "Invalid Request: method must be a string");
        var name = method.GetString()!;

        byte[]? rawId = null;
        if (root.TryGetProperty("id", out var id))
        {
            if (JsonMarshal.GetRawUtf8Value(id).Length > MaxIdBytes && id.ValueKind is (JsonValueKind.String or JsonValueKind.Number))
                return new JsonRpcInvalid(McpErrors.InvalidRequest, $"Invalid Request: id is longer than {MaxIdBytes} bytes");
            rawId = RawIdOf(id);
            if (rawId is null)
                return new JsonRpcInvalid(McpErrors.InvalidRequest, "Invalid Request: id must be a string or an integer");
        }

        JsonElement? parameters = null;
        if (root.TryGetProperty("params", out var p))
        {
            if (p.ValueKind != JsonValueKind.Object)
                return new JsonRpcInvalid(McpErrors.InvalidParams, "Invalid params: must be an object", rawId);
            parameters = p;
        }

        return rawId is null
            ? new JsonRpcNotification(name, parameters)
            : new JsonRpcRequest(rawId, name, parameters);
    }

    internal static byte[]? RawIdOf(JsonElement id)
    {
        switch (id.ValueKind)
        {
            case JsonValueKind.String:
                return System.Text.Encoding.UTF8.GetBytes(id.GetRawText());
            case JsonValueKind.Number:
                var text = id.GetRawText();
                foreach (var c in text.AsSpan(text[0] == '-' ? 1 : 0))
                    if (c is < '0' or > '9') return null;
                return System.Text.Encoding.UTF8.GetBytes(text);
            default:
                return null;
        }
    }
}
