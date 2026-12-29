using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class ContainersPayload
{
    private const double Mib = 1024.0 * 1024;

    /// <summary>
    /// Rows sorted by <paramref name="sort"/> (memory: current memory; cpu: cpu_pct; io: read+write MiB/s), largest first,
    /// unknown last, then by id, cut to <paramref name="limit"/>.
    /// </summary>
    public static void Write(Utf8JsonWriter w, ContainerSnapshot snapshot, int limit, string sort, ContainerRates rates)
    {
        ContainerRate? RateOf(ContainerUsage c) => rates.ById.GetValueOrDefault(c.Id);
        var rows = Rows(snapshot, limit, sort, rates);

        w.WriteStartObject();
        if (snapshot.CgroupVersion is { } v) w.WriteNumber("cgroup_version", v);
        else w.WriteNull("cgroup_version");
        w.WriteNumber("containers_total", snapshot.Containers.Count);
        w.WriteNumber("rate_window_ms", Math.Round(rates.WindowMs));
        w.WriteString("rate_source", rates.Source);
        w.WriteStartArray("containers");
        foreach (var c in rows)
        {
            w.WriteStartObject();
            w.WriteString("id", c.Id);
            w.WriteString("kind", c.Kind);
            w.WriteString("runtime", c.Runtime);
            w.WriteString("cgroup", c.Cgroup);
            PayloadUtil.Number(w, "memory_current_mib", MiB(c.MemoryCurrentBytes));
            PayloadUtil.Number(w, "memory_anon_mib", MiB(c.MemoryAnonBytes));
            PayloadUtil.Number(w, "memory_file_mib", MiB(c.MemoryFileBytes));
            PayloadUtil.Number(w, "memory_peak_mib", MiB(c.MemoryPeakBytes));
            PayloadUtil.Number(w, "memory_max_mib", MiB(c.MemoryMaxBytes));
            PayloadUtil.Number(w, "memory_pct_of_host", c.MemoryPctOfHost);
            PayloadUtil.Long(w, "oom_events", c.OomEvents);
            PayloadUtil.Long(w, "oom_kills", c.OomKills);
            PayloadUtil.Long(w, "pids", c.Pids);
            PayloadUtil.Number(w, "cpu_usage_s", c.CpuUsageUsec / 1e6);
            PayloadUtil.Number(w, "cpu_usage_sec", c.CpuUsageUsec / 1e6); // the old name, kept for the callers that use it
            PayloadUtil.Number(w, "cpu_max_cores", c.CpuMaxCores, 2);
            PayloadUtil.Long(w, "cpu_nr_throttled", c.CpuNrThrottled);
            PayloadUtil.Number(w, "cpu_throttled_s", c.CpuThrottledUsec / 1e6);
            PayloadUtil.Number(w, "io_read_mib", MiB(c.IoReadBytes));
            PayloadUtil.Number(w, "io_write_mib", MiB(c.IoWriteBytes));
            var rate = RateOf(c);
            PayloadUtil.Number(w, "cpu_pct", rate?.CpuPct);
            PayloadUtil.Number(w, "cpu_throttled_pct", rate?.CpuThrottledPct);
            PayloadUtil.Number(w, "io_read_mib_s", rate?.ReadMibPerSec, 2);
            PayloadUtil.Number(w, "io_write_mib_s", rate?.WriteMibPerSec, 2);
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

    /// <summary>
    /// Who uses how much of what limit: the same field names as <see cref="Write"/>, without unknown values. No
    /// <c>memory_max_mib</c> means no limit.
    /// </summary>
    public static void WriteCompact(Utf8JsonWriter w, ContainerSnapshot snapshot, int limit, string sort, ContainerRates rates)
    {
        w.WriteStartObject();
        w.WriteNumber("containers_total", snapshot.Containers.Count);
        w.WriteStartArray("containers");
        foreach (var c in Rows(snapshot, limit, sort, rates))
        {
            var rate = rates.ById.GetValueOrDefault(c.Id);
            w.WriteStartObject();
            w.WriteString("id", c.Id);
            if (c.Kind != "container") w.WriteString("kind", c.Kind);
            PayloadUtil.KnownString(w, "main_process", c.MainProcess);
            PayloadUtil.KnownNumber(w, "memory_current_mib", MiB(c.MemoryCurrentBytes));
            // Without it a container full of reclaimable page cache looks as if it were at its limit.
            PayloadUtil.KnownNumber(w, "memory_anon_mib", MiB(c.MemoryAnonBytes));
            PayloadUtil.KnownNumber(w, "memory_max_mib", MiB(c.MemoryMaxBytes));
            PayloadUtil.KnownNumber(w, "cpu_pct", rate?.CpuPct);
            if (sort == "io")
            {
                PayloadUtil.KnownNumber(w, "io_read_mib_s", rate?.ReadMibPerSec, 2);
                PayloadUtil.KnownNumber(w, "io_write_mib_s", rate?.WriteMibPerSec, 2);
            }

            if (c.OomKills > 0) PayloadUtil.Long(w, "oom_kills", c.OomKills);
            w.WriteEndObject();
        }

        w.WriteEndArray();
        PayloadUtil.KnownString(w, "note", snapshot.Note);
        w.WriteEndObject();
    }

    private static IEnumerable<ContainerUsage> Rows(ContainerSnapshot snapshot, int limit, string sort, ContainerRates rates)
    {
        ContainerRate? RateOf(ContainerUsage c) => rates.ById.GetValueOrDefault(c.Id);
        double? Key(ContainerUsage c) => sort switch
        {
            "cpu" => RateOf(c)?.CpuPct,
            "io" => RateOf(c)?.TotalIoMibPerSec,
            _ => c.MemoryCurrentBytes,
        };
        return snapshot.Containers
            .OrderByDescending(c => Key(c).HasValue)
            .ThenByDescending(c => Key(c) ?? 0)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .Take(limit);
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
