using System.Text.Json;

namespace SysMon.Protocol.Payloads;

public static class EarlyOomPayload
{
    public static void Write(Utf8JsonWriter w, string active, long? kernelOomKillTotal, string recentLog)
    {
        w.WriteStartObject();
        w.WriteString("active", active);
        PayloadUtil.Long(w, "kernel_oom_kill_total", kernelOomKillTotal);
        w.WriteString("recent_log", recentLog);
        w.WriteEndObject();
    }
}
