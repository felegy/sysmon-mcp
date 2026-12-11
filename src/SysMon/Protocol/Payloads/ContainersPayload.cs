using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class ContainersPayload
{
    private const double Mib = 1024.0 * 1024;

    /// <summary>Rows sorted by current memory (largest first, unknown last, then by id), cut to <paramref name="limit"/>.</summary>
    public static void Write(Utf8JsonWriter w, ContainerSnapshot snapshot, int limit)
    {
        var rows = snapshot.Containers
            .OrderByDescending(c => c.MemoryCurrentBytes.HasValue)
            .ThenByDescending(c => c.MemoryCurrentBytes ?? 0)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Take(limit);

        w.WriteStartObject();
        if (snapshot.CgroupVersion is { } v) w.WriteNumber("cgroup_version", v);
        else w.WriteNull("cgroup_version");
        w.WriteNumber("containers_total", snapshot.Containers.Count);
        w.WriteStartArray("containers");
        foreach (var c in rows)
        {
            w.WriteStartObject();
            w.WriteString("id", c.Id);
            w.WriteString("kind", c.Kind);
            w.WriteString("runtime", c.Runtime);
            w.WriteString("cgroup", c.Cgroup);
            PayloadUtil.Number(w, "memory_current_mib", MiB(c.MemoryCurrentBytes));
            PayloadUtil.Number(w, "memory_peak_mib", MiB(c.MemoryPeakBytes));
            PayloadUtil.Number(w, "memory_max_mib", MiB(c.MemoryMaxBytes));
            PayloadUtil.Number(w, "memory_pct_of_host", c.MemoryPctOfHost);
            PayloadUtil.Long(w, "oom_events", c.OomEvents);
            PayloadUtil.Long(w, "oom_kills", c.OomKills);
            PayloadUtil.Long(w, "pids", c.Pids);
            PayloadUtil.Number(w, "cpu_usage_sec", c.CpuUsageUsec / 1e6);
            PayloadUtil.Number(w, "io_read_mib", MiB(c.IoReadBytes));
            PayloadUtil.Number(w, "io_write_mib", MiB(c.IoWriteBytes));
            w.WriteStartObject("psi");
            Psi(w, "cpu", c.CpuPsi);
            Psi(w, "memory", c.MemoryPsi);
            Psi(w, "io", c.IoPsi);
            w.WriteEndObject();
            if (c.MainProcess is null) w.WriteNull("main_process");
            else w.WriteString("main_process", c.MainProcess);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (snapshot.Note is null) w.WriteNull("note");
        else w.WriteString("note", snapshot.Note);
        w.WriteEndObject();
    }

    private static double? MiB(long? bytes) => bytes / Mib;

    private static void Psi(Utf8JsonWriter w, string name, PsiResource? p)
    {
        if (p is null) { w.WriteNull(name); return; }
        w.WriteStartObject(name);
        PayloadUtil.Number(w, "some_avg10", p.Some?.Avg10);
        PayloadUtil.Number(w, "full_avg10", p.Full?.Avg10);
        w.WriteEndObject();
    }
}
