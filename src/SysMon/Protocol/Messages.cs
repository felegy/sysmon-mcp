using System.Text.Json;
using SysMon.Monitor;

namespace SysMon.Protocol;

/// <summary>Server-to-client messages for subscriptions. The listen request id is echoed exactly as received.</summary>
public static class Messages
{
    public const string SubscriptionIdKey = "io.modelcontextprotocol/subscriptionId";

    /// <summary>notifications/subscriptions/acknowledged with the honored subset of the filter.</summary>
    public static byte[] ListenAck(byte[] rawId, IReadOnlyList<string> honoredUris) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WriteString("method", "notifications/subscriptions/acknowledged");
        w.WriteStartObject("params");
        WriteMeta(w, rawId);
        w.WriteStartObject("notifications");
        w.WriteStartArray("resourceSubscriptions");
        foreach (var uri in honoredUris) w.WriteStringValue(uri);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    });

    /// <summary>notifications/resources/updated for a subscribed URI.</summary>
    public static byte[] ResourceUpdated(byte[] rawId, string uri) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WriteString("method", "notifications/resources/updated");
        w.WriteStartObject("params");
        WriteMeta(w, rawId);
        w.WriteString("uri", uri);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    /// <summary>The graceful end of a listen request: its response, echoing the id exactly.</summary>
    public static byte[] ListenComplete(byte[] rawId) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WritePropertyName("id");
        w.WriteRawValue(rawId, skipInputValidation: true);
        w.WriteStartObject("result");
        w.WriteString("resultType", "complete");
        WriteMeta(w, rawId);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    /// <summary>Legacy push: a logging notification carrying the status and its reasons.</summary>
    public static byte[] LegacyStatus(HealthStatus status, IReadOnlyList<string> reasons) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WriteString("method", "notifications/message");
        w.WriteStartObject("params");
        w.WriteString("level", status switch
        {
            HealthStatus.Critical => "critical",
            HealthStatus.Warn => "warning",
            _ => "info",
        });
        w.WriteString("logger", "sysmon");
        w.WriteStartObject("data");
        w.WriteString("status", status.ToWire());
        w.WriteStartArray("reasons");
        foreach (var r in reasons) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteEndObject();
        w.WriteEndObject();
    });

    /// <summary>A JSON-RPC error response for transport-level failures; a null id is written as JSON null.</summary>
    public static byte[] Error(byte[]? rawId, int code, string message) => JsonOut.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("jsonrpc", "2.0");
        w.WritePropertyName("id");
        if (rawId is null) w.WriteNullValue();
        else w.WriteRawValue(rawId, skipInputValidation: true);
        w.WriteStartObject("error");
        w.WriteNumber("code", code);
        w.WriteString("message", message);
        w.WriteEndObject();
        w.WriteEndObject();
    });

    internal static void WriteMeta(Utf8JsonWriter w, byte[] rawId)
    {
        w.WriteStartObject("_meta");
        w.WritePropertyName(SubscriptionIdKey);
        w.WriteRawValue(rawId, skipInputValidation: true);
        w.WriteEndObject();
    }
}
