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

        w.WriteString("sampled_at", PayloadUtil.Iso(report.Sample.At));
        w.WriteEndObject();
    }
}
