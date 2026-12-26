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
    public static void Write(Utf8JsonWriter w, bool persistent, long retentionSeconds, IReadOnlyList<SysEvent> events, long droppedTotal, bool truncated = false)
    {
        w.WriteStartObject();
        w.WriteBoolean("persistent", persistent);
        w.WriteNumber("retention_s", retentionSeconds);
        w.WriteStartArray("events");
        foreach (var e in events) EventJson.Write(w, e);
        w.WriteEndArray();
        w.WriteNumber("dropped_total", droppedTotal);
        if (truncated) w.WriteBoolean("truncated", true);
        w.WriteEndObject();
    }

    /// <summary>
    /// What an agent needs to follow the history: the same field names as <see cref="Write"/>, but without the top processes and
    /// containers of the snapshot and without anything that is null or as expected.
    /// </summary>
    public static void WriteCompact(Utf8JsonWriter w, bool persistent, IReadOnlyList<SysEvent> events, long droppedTotal, bool truncated)
    {
        w.WriteStartObject();
        if (!persistent) w.WriteBoolean("persistent", false);
        w.WriteStartArray("events");
        foreach (var e in events) Event(w, e);
        w.WriteEndArray();
        if (truncated) w.WriteBoolean("truncated", true);
        if (droppedTotal > 0) w.WriteNumber("dropped_total", droppedTotal);
        w.WriteEndObject();
    }

    private static void Event(Utf8JsonWriter w, SysEvent e)
    {
        w.WriteStartObject();
        w.WriteString("at", PayloadUtil.Iso(e.At));
        w.WriteString("kind", e.Kind);
        PayloadUtil.KnownString(w, "from", e.From);
        PayloadUtil.KnownString(w, "to", e.To);
        if (e.Reasons is { Count: > 0 } reasons)
        {
            w.WriteStartArray("reasons");
            foreach (var r in reasons) w.WriteStringValue(r);
            w.WriteEndArray();
        }

        if (e.Kill is { } k)
        {
            w.WriteStartObject("kill");
            w.WriteString("killer", k.Killer);
            w.WriteString("signal", k.Signal);
            w.WriteNumber("pid", k.Pid);
            w.WriteString("name", k.Name);
            PayloadUtil.KnownNumber(w, "rss_mib", k.RssMib);
            PayloadUtil.KnownString(w, "user", k.User);
            PayloadUtil.KnownString(w, "parent", k.Parent);
            // The unit of a container's process only repeats the container id.
            if (k.ContainerId is not null) w.WriteString("container_id", k.ContainerId);
            else PayloadUtil.KnownString(w, "unit", k.Unit);
            PayloadUtil.KnownString(w, "constraint", k.Constraint);
            PayloadUtil.KnownNumber(w, "memory_max_mib", k.MemoryMaxMib);
            w.WriteEndObject();
        }

        if (e.Service is { } sv)
        {
            w.WriteStartObject("service");
            w.WriteString("action", sv.Action);
            PayloadUtil.KnownString(w, "version", sv.Version);
            w.WriteEndObject();
        }

        if (e.Snapshot.RamAvailablePct is not null || e.Snapshot.SwapFreePct is not null)
        {
            w.WriteStartObject("snapshot");
            PayloadUtil.KnownNumber(w, "ram_available_pct", e.Snapshot.RamAvailablePct);
            PayloadUtil.KnownNumber(w, "swap_free_pct", e.Snapshot.SwapFreePct);
            w.WriteEndObject();
        }

        w.WriteEndObject();
    }
}
