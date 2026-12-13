using System.Text.Json;
using SysMon.Monitor;

namespace SysMon.Protocol.Payloads;

public static class PeaksPayload
{
    public static void Write(Utf8JsonWriter w, PeakSummary s)
    {
        w.WriteStartObject();
        PayloadUtil.Number(w, "window_s", s.WindowSeconds, 0);
        w.WriteNumber("sample_count", s.SampleCount);
        PayloadUtil.Number(w, "min_ram_available_pct", s.MinRamAvailablePct);
        PayloadUtil.Number(w, "min_ram_available_mib", s.MinRamAvailableMib, 0);
        PayloadUtil.Number(w, "min_swap_free_pct", s.MinSwapFreePct);
        PayloadUtil.Number(w, "max_ram_drop_pp", s.MaxRamDropPp);
        PayloadUtil.Number(w, "max_psi_some_avg10", s.MaxPsiSomeAvg10);
        PayloadUtil.Number(w, "max_psi_full_avg10", s.MaxPsiFullAvg10);
        PayloadUtil.Number(w, "max_psi_io_full_avg10", s.MaxPsiIoFullAvg10);
        PayloadUtil.Number(w, "max_psi_cpu_some_avg10", s.MaxPsiCpuSomeAvg10);
        PayloadUtil.Number(w, "min_disk_avail_pct", s.MinDiskAvailablePct);
        if (s.MinDiskMount is null) w.WriteNull("min_disk_mount");
        else w.WriteString("min_disk_mount", s.MinDiskMount);
        PayloadUtil.Number(w, "min_docker_data_avail_pct", s.MinDockerDataAvailablePct);
        PayloadUtil.Number(w, "max_server_rss_mib", s.MaxServerRssMib, 1);
        w.WriteString("worst_status", s.WorstStatus.ToWire());
        PayloadUtil.Long(w, "kernel_oom_kills", s.KernelOomKills);
        w.WriteStartArray("containers");
        foreach (var c in s.Containers ?? [])
        {
            w.WriteStartObject();
            w.WriteString("id", c.Id);
            w.WriteString("kind", c.Kind);
            w.WriteString("runtime", c.Runtime);
            PayloadUtil.Number(w, "cpu_pct_max", c.CpuPctMax);
            PayloadUtil.Number(w, "io_mib_s_max", c.IoMibPerSecMax, 2);
            PayloadUtil.Number(w, "memory_peak_mib", c.MemoryPeakBytes / (1024.0 * 1024));
            w.WriteNumber("oom_kills", c.OomKills);
            w.WriteString("last_seen", PayloadUtil.Iso(c.LastSeen));
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("watched");
        foreach (var c in s.Watched ?? [])
        {
            w.WriteStartObject();
            w.WriteString("cgroup", c.Path);
            w.WriteString("name", c.Name);
            PayloadUtil.Number(w, "max_working_set_mib", c.MaxWorkingSetMib, 1);
            PayloadUtil.Number(w, "max_pct_of_limit", c.MaxPctOfLimit);
            PayloadUtil.Number(w, "max_psi_some_avg10", c.MaxPsiSomeAvg10, 2);
            w.WriteNumber("oom_kills", c.OomKills);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("transitions");
        foreach (var t in s.Transitions)
        {
            w.WriteStartObject();
            w.WriteString("at", PayloadUtil.Iso(t.At));
            w.WriteString("from", t.From.ToWire());
            w.WriteString("to", t.To.ToWire());
            w.WriteStartArray("reasons");
            foreach (var r in t.Reasons) w.WriteStringValue(r);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
