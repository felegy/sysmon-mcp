namespace SysMon.Metrics;

/// <summary>
/// Free space of the writable real filesystems. Writability comes from the host mount namespace (/proc/1/mountinfo,
/// falling back to proc/self/mountinfo): ProtectSystem=strict makes the service's own view read-only. A mount whose
/// path is covered by another device in the service's own namespace (ProtectHome, PrivateTmp) is not measured; a device
/// with several mounts (bind mounts) is shown once, at its first visible root=/ mount, else its shortest visible one.
/// </summary>
public sealed class DiskReader(ProcFs fs, IFsStats stats, MountPatterns? exclusion = null, MountPatterns? critical = null)
{
    public IReadOnlyList<DiskMount> Read()
    {
        var selfText = fs.ReadText("proc/self/mountinfo");
        var hostText = fs.ReadText("proc/1/mountinfo") ?? selfText;
        if (hostText is null) return [];

        var own = selfText is null ? null : MountInfoParser.Parse(selfText);
        var exclude = exclusion ?? MountPatterns.Excluded;
        var canBeCritical = critical ?? MountPatterns.Critical;
        var result = new List<DiskMount>();
        foreach (var c in MountSelector.Choose(MountInfoParser.Parse(hostText), own))
        {
            var mount = c.Visible
                ? Measure(c)
                : new DiskMount(c.Entry.MountPoint, c.Entry.FsType, false, null, null, null, null, null, c.BindMounts, c.DockerData);
            result.Add(mount with { Excluded = exclude.Matches(mount.MountPoint), CanBeCritical = c.MountPoints.Any(canBeCritical.Matches) });
        }
        return result.OrderBy(m => m.MountPoint, StringComparer.Ordinal).ToList();
    }

    private DiskMount Measure(MountSelector.Choice c)
    {
        var e = c.Entry;
        var s = stats.Stat(e.MountPoint);
        if (s is null || s.Error is not null)
            return new DiskMount(e.MountPoint, e.FsType, true, null, null, null, null, null, c.BindMounts, c.DockerData, s?.Error ?? "unavailable");

        var size = Bytes(s.Blocks, s.FragmentSize);
        var avail = Bytes(s.BlocksAvail, s.FragmentSize);
        double? availPct = s.Blocks == 0 ? null : (double)s.BlocksAvail / s.Blocks * 100;
        double? inodesPct = s.Files == 0 ? null : (double)s.FilesAvail / s.Files * 100;
        return new DiskMount(e.MountPoint, e.FsType, true, size, avail, availPct, ToLong(s.Files), inodesPct, c.BindMounts, c.DockerData);
    }

    private static long Bytes(ulong blocks, ulong frsize) => ToLong(blocks * frsize);

    private static long ToLong(ulong v) => v > long.MaxValue ? long.MaxValue : (long)v;
}
