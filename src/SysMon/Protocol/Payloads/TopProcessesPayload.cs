using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class TopProcessesPayload
{
    public static void Write(Utf8JsonWriter w, IReadOnlyList<ProcessMem> processes)
    {
        w.WriteStartObject();
        w.WriteStartArray("processes");
        foreach (var p in processes)
        {
            w.WriteStartObject();
            w.WriteNumber("pid", p.Pid);
            w.WriteString("name", p.Name);
            w.WriteNumber("rss_mib", PayloadUtil.ToMib(p.RssBytes));
            w.WriteString("cgroup", p.Cgroup);
            w.WriteString("container_id", p.ContainerId);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
