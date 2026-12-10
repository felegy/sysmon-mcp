using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class MemoryPayload
{
    public static void Write(Utf8JsonWriter w, MemInfo m)
    {
        w.WriteStartObject();
        w.WriteNumber("ram_total_mib", PayloadUtil.ToMib(m.TotalBytes));
        w.WriteNumber("ram_available_mib", PayloadUtil.ToMib(m.AvailableBytes));
        PayloadUtil.Number(w, "ram_available_pct", m.AvailablePct);
        w.WriteNumber("swap_total_mib", PayloadUtil.ToMib(m.SwapTotalBytes));
        w.WriteNumber("swap_free_mib", PayloadUtil.ToMib(m.SwapFreeBytes));
        PayloadUtil.Number(w, "swap_free_pct", m.SwapFreePct);
        w.WriteEndObject();
    }
}
