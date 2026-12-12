using System.Text.Json;
using SysMon.Events;

namespace SysMon.Protocol.Payloads;

public static class EventsPayload
{
    /// <summary>
    /// <c>persistent</c>: events are written to the state directory (false: memory only, lost on restart);
    /// <c>retention_s</c>: how long events are kept; <c>events</c>: newest first, each as it is stored in events.jsonl;
    /// <c>dropped_total</c>: events the rate limit discarded (the retained ones carry their share as <c>dropped</c>).
    /// </summary>
    public static void Write(Utf8JsonWriter w, bool persistent, long retentionSeconds, IReadOnlyList<SysEvent> events, long droppedTotal)
    {
        w.WriteStartObject();
        w.WriteBoolean("persistent", persistent);
        w.WriteNumber("retention_s", retentionSeconds);
        w.WriteStartArray("events");
        foreach (var e in events) EventJson.Write(w, e);
        w.WriteEndArray();
        w.WriteNumber("dropped_total", droppedTotal);
        w.WriteEndObject();
    }
}
