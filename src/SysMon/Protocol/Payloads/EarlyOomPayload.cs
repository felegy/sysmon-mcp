using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class EarlyOomPayload
{
    public const int RecentLogLines = 10;
    public const int MaxKills = 20;

    /// <summary>
    /// <c>recent_log</c> is the last 10 journal lines without the short-iso "time host unit[pid]: " prefix;
    /// <c>kills_in_log</c> counts kill events in all lines read; <c>kills</c> has the newest 20, oldest first.
    /// </summary>
    public static void Write(Utf8JsonWriter w, string active, long? kernelOomKillTotal, string journal)
    {
        var all = EarlyOomLogParser.Parse(journal);
        w.WriteStartObject();
        w.WriteString("active", active);
        PayloadUtil.Long(w, "kernel_oom_kill_total", kernelOomKillTotal);
        w.WriteString("recent_log", EarlyOomLogParser.LastLines(journal, RecentLogLines));
        w.WriteNumber("kills_in_log", all.Count);
        w.WriteStartArray("kills");
        foreach (var k in all.Skip(Math.Max(0, all.Count - MaxKills)))
        {
            w.WriteStartObject();
            w.WriteString("at", k.At);
            w.WriteString("signal", k.Signal);
            w.WriteNumber("pid", k.Pid);
            w.WriteString("name", k.Name);
            PayloadUtil.Long(w, "rss_mib", k.RssMib);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
