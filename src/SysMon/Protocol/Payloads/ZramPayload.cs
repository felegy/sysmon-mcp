using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class ZramPayload
{
    public static void Write(Utf8JsonWriter w, IReadOnlyList<ZramDevice> devices)
    {
        w.WriteStartObject();
        w.WriteStartArray("devices");
        foreach (var d in devices)
        {
            w.WriteStartObject();
            w.WriteString("name", d.Name);
            w.WriteNumber("disksize_mib", PayloadUtil.ToMib(d.DiskSizeBytes));
            w.WriteNumber("stored_data_mib", PayloadUtil.ToMib(d.OrigDataBytes));
            w.WriteNumber("compressed_mib", PayloadUtil.ToMib(d.ComprDataBytes));
            w.WriteNumber("ram_used_mib", PayloadUtil.ToMib(d.MemUsedBytes));
            PayloadUtil.Number(w, "ratio", d.Ratio, 2);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
