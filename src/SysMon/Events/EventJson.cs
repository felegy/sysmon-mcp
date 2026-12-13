using System.Globalization;
using System.Text.Json;
using SysMon.Protocol.Payloads;

namespace SysMon.Events;

/// <summary>
/// The one JSON shape of an event: a line of events.jsonl and an element of the <c>events</c> tool's array. Writing uses
/// Utf8JsonWriter (compact, so a line never contains a newline); parsing never throws.
/// </summary>
internal static class EventJson
{
    public static void Write(Utf8JsonWriter w, SysEvent e)
    {
        w.WriteStartObject();
        w.WriteString("at", PayloadUtil.Iso(e.At));
        w.WriteString("kind", e.Kind);
        w.WriteString("from", e.From);
        w.WriteString("to", e.To);
        if (e.Reasons is null) w.WriteNull("reasons");
        else
        {
            w.WriteStartArray("reasons");
            foreach (var r in e.Reasons) w.WriteStringValue(r);
            w.WriteEndArray();
        }

        if (e.Kill is not { } k) w.WriteNull("kill");
        else
        {
            w.WriteStartObject("kill");
            w.WriteString("at", k.At);
            w.WriteString("killer", k.Killer);
            w.WriteString("signal", k.Signal);
            w.WriteNumber("pid", k.Pid);
            w.WriteString("name", k.Name);
            PayloadUtil.Long(w, "rss_mib", k.RssMib);
            PayloadUtil.Long(w, "uid", k.Uid);
            w.WriteString("user", k.User);
            PayloadUtil.Long(w, "ppid", k.Ppid);
            w.WriteString("parent", k.Parent);
            w.WriteString("cgroup", k.Cgroup);
            w.WriteString("unit", k.Unit);
            w.WriteString("container_id", k.ContainerId);
            w.WriteString("identified_by", k.IdentifiedBy);
            w.WriteString("constraint", k.Constraint);
            w.WriteString("memcg", k.Memcg);
            PayloadUtil.Long(w, "memory_max_mib", k.MemoryMaxMib);
            PayloadUtil.Long(w, "oom_score_adj", k.OomScoreAdj);
            w.WriteEndObject();
        }

        if (e.Service is not { } sv) w.WriteNull("service");
        else
        {
            w.WriteStartObject("service");
            w.WriteString("action", sv.Action);
            w.WriteString("version", sv.Version);
            w.WriteEndObject();
        }

        var s = e.Snapshot;
        w.WriteStartObject("snapshot");
        PayloadUtil.Number(w, "ram_available_pct", s.RamAvailablePct);
        PayloadUtil.Number(w, "swap_free_pct", s.SwapFreePct);
        PayloadUtil.Number(w, "psi_memory_some_avg10", s.PsiMemorySomeAvg10, 2);
        PayloadUtil.Number(w, "psi_memory_full_avg10", s.PsiMemoryFullAvg10, 2);
        PayloadUtil.Number(w, "psi_io_full_avg10", s.PsiIoFullAvg10, 2);
        PayloadUtil.Number(w, "psi_cpu_some_avg10", s.PsiCpuSomeAvg10, 2);
        w.WriteStartArray("top_processes");
        foreach (var p in s.TopProcesses)
        {
            w.WriteStartObject();
            w.WriteNumber("pid", p.Pid);
            w.WriteString("name", p.Name);
            PayloadUtil.Long(w, "uid", p.Uid);
            w.WriteNumber("rss_mib", p.RssMib);
            w.WriteString("container_id", p.ContainerId);
            w.WriteString("unit", p.Unit);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("top_containers");
        foreach (var c in s.TopContainers)
        {
            w.WriteStartObject();
            w.WriteString("id", c.Id);
            w.WriteString("kind", c.Kind);
            PayloadUtil.Number(w, "memory_current_mib", c.MemoryCurrentMib);
            PayloadUtil.Number(w, "memory_anon_mib", c.MemoryAnonMib);
            PayloadUtil.Number(w, "memory_file_mib", c.MemoryFileMib);
            PayloadUtil.Number(w, "cpu_pct", c.CpuPct);
            PayloadUtil.Number(w, "cpu_throttled_pct", c.CpuThrottledPct);
            PayloadUtil.Number(w, "io_read_mib_s", c.IoReadMibPerSec);
            PayloadUtil.Number(w, "io_write_mib_s", c.IoWriteMibPerSec);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteStartArray("watched");
        foreach (var c in s.Watched)
        {
            w.WriteStartObject();
            w.WriteString("name", c.Name);
            PayloadUtil.Number(w, "working_set_mib", c.WorkingSetMib);
            PayloadUtil.Number(w, "pct_of_limit", c.PctOfLimit);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        w.WriteEndObject();
        w.WriteNumber("dropped", e.Dropped);
        w.WriteEndObject();
    }

    /// <summary>The event of one line, or null for anything that is not a well-formed event. Never throws.</summary>
    public static SysEvent? TryParse(ReadOnlySpan<byte> line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line.ToArray());
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            if (Str(r, "at") is not { } atText
                || !DateTimeOffset.TryParse(atText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                return null;
            var kind = Str(r, "kind");
            if (kind is not (SysEvent.StatusKind or SysEvent.KillKind or SysEvent.ServiceKind)) return null;

            IReadOnlyList<string>? reasons = null;
            if (r.TryGetProperty("reasons", out var rs) && rs.ValueKind == JsonValueKind.Array)
                reasons = [.. rs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)];

            EventKill? kill = null;
            if (r.TryGetProperty("kill", out var k) && k.ValueKind == JsonValueKind.Object)
            {
                if (Int(k, "pid") is not { } pid || Str(k, "name") is not { } name || Str(k, "signal") is not { } signal) return null;
                kill = new EventKill(Str(k, "at"), signal, (int)pid, name, Int(k, "rss_mib"), (int?)Int(k, "uid"), Str(k, "user"),
                    (int?)Int(k, "ppid"), Str(k, "parent"), Str(k, "cgroup"), Str(k, "unit"), Str(k, "container_id"), Str(k, "identified_by"),
                    Str(k, "killer") is { Length: > 0 } killer ? killer : "earlyoom", Str(k, "constraint"), Str(k, "memcg"),
                    Int(k, "memory_max_mib"), (int?)Int(k, "oom_score_adj"));
            }

            if (kind == SysEvent.KillKind && kill is null) return null;

            EventService? service = null;
            if (r.TryGetProperty("service", out var sv) && sv.ValueKind == JsonValueKind.Object && Str(sv, "action") is { } action)
                service = new EventService(action, Str(sv, "version"));
            if (kind == SysEvent.ServiceKind && service is null) return null;

            var snapshot = EventSnapshot.Empty;
            if (r.TryGetProperty("snapshot", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                var procs = new List<EventProcess>();
                if (s.TryGetProperty("top_processes", out var tp) && tp.ValueKind == JsonValueKind.Array)
                    foreach (var p in tp.EnumerateArray())
                        if (p.ValueKind == JsonValueKind.Object && Int(p, "pid") is { } ppid && Str(p, "name") is { } pname)
                            procs.Add(new EventProcess((int)ppid, pname, (int?)Int(p, "uid"), Int(p, "rss_mib") ?? 0, Str(p, "container_id"), Str(p, "unit")));
                var conts = new List<EventContainer>();
                if (s.TryGetProperty("top_containers", out var tc) && tc.ValueKind == JsonValueKind.Array)
                    foreach (var c in tc.EnumerateArray())
                        if (c.ValueKind == JsonValueKind.Object && Str(c, "id") is { } id)
                            conts.Add(new EventContainer(id, Str(c, "kind") ?? "container", Num(c, "memory_current_mib"), Num(c, "cpu_pct"),
                                Num(c, "io_read_mib_s"), Num(c, "io_write_mib_s"), Num(c, "memory_anon_mib"), Num(c, "memory_file_mib"), Num(c, "cpu_throttled_pct")));
                var watched = new List<EventWatched>();
                if (s.TryGetProperty("watched", out var tw) && tw.ValueKind == JsonValueKind.Array)
                    foreach (var c in tw.EnumerateArray())
                        if (c.ValueKind == JsonValueKind.Object && Str(c, "name") is { } wname)
                            watched.Add(new EventWatched(wname, Num(c, "working_set_mib"), Num(c, "pct_of_limit")));
                snapshot = new EventSnapshot(Num(s, "ram_available_pct"), Num(s, "swap_free_pct"), Num(s, "psi_memory_some_avg10"),
                    Num(s, "psi_memory_full_avg10"), Num(s, "psi_io_full_avg10"), Num(s, "psi_cpu_some_avg10"), procs, conts, watched);
            }

            var dropped = (int)Math.Clamp(Int(r, "dropped") ?? 0, 0, int.MaxValue);
            return new SysEvent(at, kind!, Str(r, "from"), Str(r, "to"), reasons, kill, snapshot, dropped, service);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;

    private static double? Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;
}
