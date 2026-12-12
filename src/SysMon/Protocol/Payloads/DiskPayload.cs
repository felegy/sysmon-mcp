using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class DiskPayload
{
    public static void Write(Utf8JsonWriter w, IReadOnlyList<DiskMount> mounts)
    {
        w.WriteStartObject();
        w.WriteStartArray("mounts");
        foreach (var m in mounts)
        {
            w.WriteStartObject();
            w.WriteString("mount", m.MountPoint);
            w.WriteString("fs_type", m.FsType);
            w.WriteBoolean("visible", m.Visible);
            PayloadUtil.Long(w, "size_mib", m.SizeBytes is { } s ? PayloadUtil.ToMib(s) : null);
            PayloadUtil.Long(w, "avail_mib", m.AvailBytes is { } a ? PayloadUtil.ToMib(a) : null);
            PayloadUtil.Number(w, "avail_pct", m.AvailPct);
            PayloadUtil.Long(w, "inodes_total", m.InodesTotal);
            PayloadUtil.Number(w, "inodes_free_pct", m.InodesFreePct);
            w.WriteNumber("bind_mounts", m.BindMounts);
            w.WriteBoolean("docker_data", m.DockerData);
            w.WriteBoolean("excluded", m.Excluded);
            if (m.Error is null) w.WriteNull("error");
            else w.WriteString("error", m.Error);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }
}
