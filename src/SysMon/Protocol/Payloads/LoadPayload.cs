using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class LoadPayload
{
    public static void Write(Utf8JsonWriter w, LoadAvg load, int cpus)
    {
        w.WriteStartObject();
        PayloadUtil.Number(w, "load1", load.Load1, 2);
        PayloadUtil.Number(w, "load5", load.Load5, 2);
        PayloadUtil.Number(w, "load15", load.Load15, 2);
        w.WriteNumber("cpus", cpus);
        w.WriteEndObject();
    }
}
