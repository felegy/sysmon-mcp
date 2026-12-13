using System.Text.Json;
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

        PayloadUtil.Number(w, "server_rss_mib", report.Sample.Server is { } sv ? sv.RssBytes / (1024.0 * 1024.0) : null, 1);
        PayloadUtil.Number(w, "server_rss_peak_mib", report.Sample.Server is { } sp ? sp.PeakBytes / (1024.0 * 1024.0) : null, 1);

        w.WriteString("sampled_at", PayloadUtil.Iso(report.Sample.At));
        w.WriteEndObject();
    }
}
