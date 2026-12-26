using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Protocol.Payloads;

public static class HealthPayload
{
    public static void Write(Utf8JsonWriter w, HealthReport report)
    {
        w.WriteStartObject();
        w.WriteString("status", report.Status.ToWire());
        w.WriteString("fresh_status", report.FreshStatus.ToWire());
        if (report.MonitorStatus is { } m) w.WriteString("monitor_status", m.ToWire());
        else w.WriteNull("monitor_status");
        w.WriteStartArray("reasons");
        foreach (var r in report.Reasons) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WriteStartArray("notes");
        foreach (var n in report.Notes ?? []) w.WriteStringValue(n);
        w.WriteEndArray();

        if (report.Sample.Memory is { } mem)
        {
            w.WritePropertyName("memory");
            MemoryPayload.Write(w, mem);
        }
        else
        {
            w.WriteNull("memory");
        }

        if (report.Sample.MemoryPressure is { } psi)
        {
            w.WritePropertyName("psi_memory");
            PsiPayload.WriteResource(w, psi);
        }
        else
        {
            w.WriteNull("psi_memory");
        }

        PayloadUtil.Number(w, "psi_memory_some_rate_pct", report.PsiRates?.Some, 2);
        PayloadUtil.Number(w, "psi_memory_full_rate_pct", report.PsiRates?.Full, 2);

        if (report.Sample.IoPressure is { } io)
        {
            w.WritePropertyName("psi_io");
            PsiPayload.WriteResource(w, io);
        }
        else
        {
            w.WriteNull("psi_io");
        }

        if (report.Sample.CpuPressure is { } cpu)
        {
            w.WritePropertyName("psi_cpu");
            PsiPayload.WriteResource(w, cpu);
        }
        else
        {
            w.WriteNull("psi_cpu");
        }

        PayloadUtil.Number(w, "disk_busy_pct", report.Sample.DiskBusy?.Latest);
        PayloadUtil.Number(w, "disk_queue_depth", report.Sample.DiskBusy?.QueueLatest, 2);
        PayloadUtil.Number(w, "disk_window_s", report.Sample.DiskBusy?.WindowSeconds);
        w.WriteBoolean("io_psi_without_disk_activity", report.IoPsiWithoutDiskActivity);

        if (report.LastKillAt is { } lastKill) w.WriteString("last_kill_at", lastKill);
        else w.WriteNull("last_kill_at");

        w.WriteStartArray("disks");
        foreach (var d in report.Sample.Disks)
        {
            if (!d.Visible) continue;
            w.WriteStartObject();
            w.WriteString("mount", d.MountPoint);
            PayloadUtil.Number(w, "avail_pct", d.AvailPct);
            PayloadUtil.Long(w, "avail_mib", d.AvailBytes is { } a ? PayloadUtil.ToMib(a) : null);
            PayloadUtil.Number(w, "inodes_free_pct", d.InodesFreePct);
            w.WriteBoolean("docker_data", d.DockerData);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        w.WriteStartArray("watched");
        foreach (var c in report.Sample.Watched) WriteWatched(w, c);
        w.WriteEndArray();

        PayloadUtil.Number(w, "server_rss_mib", report.Sample.Server is { } sv ? sv.RssBytes / (1024.0 * 1024.0) : null, 1);
        PayloadUtil.Number(w, "server_rss_peak_mib", report.Sample.Server is { } sp ? sp.PeakBytes / (1024.0 * 1024.0) : null, 1);

        w.WriteString("sampled_at", PayloadUtil.Iso(report.Sample.At));
        w.WriteEndObject();
    }

    /// <summary>
    /// The status, why, and how much memory is left: the same field names as <see cref="Write"/>, without the figures that
    /// already show up in a reason or a note when they matter, and without empty and unknown fields.
    /// </summary>
    public static void WriteCompact(Utf8JsonWriter w, HealthReport report)
    {
        w.WriteStartObject();
        w.WriteString("status", report.Status.ToWire());
        w.WriteStartArray("reasons");
        foreach (var r in report.Reasons) w.WriteStringValue(r);
        w.WriteEndArray();
        if (report.Notes is { Count: > 0 } notes)
        {
            w.WriteStartArray("notes");
            foreach (var n in notes) w.WriteStringValue(n);
            w.WriteEndArray();
        }

        if (report.Sample.Memory is { } mem)
        {
            w.WriteStartObject("memory");
            w.WriteNumber("ram_available_mib", PayloadUtil.ToMib(mem.AvailableBytes));
            PayloadUtil.KnownNumber(w, "ram_available_pct", mem.AvailablePct);
            PayloadUtil.KnownNumber(w, "swap_free_pct", mem.SwapFreePct);
            w.WriteEndObject();
        }

        PayloadUtil.KnownString(w, "last_kill_at", report.LastKillAt);
        var watched = report.Sample.Watched.Where(c => c.Present).ToList();
        if (watched.Count > 0)
        {
            w.WriteStartArray("watched");
            foreach (var c in watched)
            {
                w.WriteStartObject();
                w.WriteString("name", c.Name);
                PayloadUtil.KnownNumber(w, "working_set_mib", c.WorkingSetBytes / (1024.0 * 1024.0), 0);
                PayloadUtil.KnownNumber(w, "pct_of_limit", c.PctOfLimit);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    private static void WriteWatched(Utf8JsonWriter w, WatchedUsage c)
    {
        static double? Mib(long? bytes) => bytes is { } b ? b / (1024.0 * 1024.0) : null;
        w.WriteStartObject();
        w.WriteString("cgroup", c.Path);
        w.WriteString("name", c.Name);
        w.WriteBoolean("present", c.Present);
        PayloadUtil.Number(w, "memory_current_mib", Mib(c.CurrentBytes));
        PayloadUtil.Number(w, "working_set_mib", Mib(c.WorkingSetBytes));
        PayloadUtil.Number(w, "memory_anon_mib", Mib(c.AnonBytes));
        PayloadUtil.Number(w, "memory_file_mib", Mib(c.FileBytes));
        PayloadUtil.Number(w, "memory_high_mib", Mib(c.HighBytes));
        PayloadUtil.Number(w, "memory_max_mib", Mib(c.MaxBytes));
        PayloadUtil.Number(w, "swap_current_mib", Mib(c.SwapCurrentBytes));
        PayloadUtil.Number(w, "swap_max_mib", Mib(c.SwapMaxBytes));
        if (c.Limit is { } limit) w.WriteString("limit", limit);
        else w.WriteNull("limit");
        PayloadUtil.Number(w, "pct_of_limit", c.PctOfLimit);
        if (c.Events is { } e)
        {
            w.WriteStartObject("events");
            PayloadUtil.Long(w, "high", e.High);
            PayloadUtil.Long(w, "max", e.Max);
            PayloadUtil.Long(w, "oom", e.Oom);
            PayloadUtil.Long(w, "oom_kill", e.OomKill);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("events");
        }

        if (c.Psi is { } psi)
        {
            w.WriteStartObject("psi_memory");
            PayloadUtil.Number(w, "some_avg10", psi.Some?.Avg10, 2);
            PayloadUtil.Number(w, "full_avg10", psi.Full?.Avg10, 2);
            w.WriteEndObject();
        }
        else
        {
            w.WriteNull("psi_memory");
        }

        PayloadUtil.Number(w, "stall_rate_pct", c.StallRatePct, 2);
        w.WriteEndObject();
    }
}
