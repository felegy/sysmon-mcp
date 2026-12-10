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

    internal static void WriteMeta(System.Text.Json.Utf8JsonWriter w, byte[] rawId)
    {
        w.WriteStartObject("_meta");
        w.WritePropertyName(SubscriptionIdKey);
        w.WriteRawValue(rawId, skipInputValidation: true);
        w.WriteEndObject();
    }
}
