using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class PsiPayload
{
    /// <summary>{some: {...} | null, full: {...} | null}</summary>
    public static void WriteResource(Utf8JsonWriter w, PsiResource r)
    {
        w.WriteStartObject();
        WriteLine(w, "some", r.Some);
        WriteLine(w, "full", r.Full);
        w.WriteEndObject();
    }

    /// <summary>{cpu, memory, io}, each null if missing.</summary>
    public static void WritePressure(Utf8JsonWriter w, PressureInfo p)
    {
        w.WriteStartObject();
        WriteOptional(w, "cpu", p.Cpu);
        WriteOptional(w, "memory", p.Memory);
        WriteOptional(w, "io", p.Io);
        w.WriteEndObject();
    }

    private static void WriteOptional(Utf8JsonWriter w, string name, PsiResource? r)
    {
        if (r is null)
        {
            w.WriteNull(name);
            return;
        }
        w.WritePropertyName(name);
        WriteResource(w, r);
    }

    private static void WriteLine(Utf8JsonWriter w, string name, PsiLine? line)
    {
        if (line is null)
        {
            w.WriteNull(name);
            return;
        }
        w.WriteStartObject(name);
        PayloadUtil.Number(w, "avg10", line.Avg10, 2);
        PayloadUtil.Number(w, "avg60", line.Avg60, 2);
        PayloadUtil.Number(w, "avg300", line.Avg300, 2);
        w.WriteNumber("total_us", line.TotalUs);
        w.WriteEndObject();
    }
}
