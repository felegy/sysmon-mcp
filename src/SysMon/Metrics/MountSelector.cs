namespace SysMon.Metrics;

public static class MountSelector
{
    private static readonly HashSet<string> RealFileSystems =
        new(StringComparer.Ordinal) { "ext2", "ext3", "ext4", "xfs", "btrfs", "f2fs", "zfs", "vfat", "exfat" };

    /// <summary>One displayed row per device: the chosen mount, whether the service sees it, and its siblings.</summary>
    public sealed record Choice(MountInfoEntry Entry, bool Visible, int BindMounts, bool DockerData, IReadOnlyList<string> MountPoints);

    /// <summary>
    /// One <see cref="Choice"/> per major:minor among the rw real-filesystem mounts of <paramref name="host"/>, in order
    /// of first appearance. A mount is visible if <paramref name="own"/> (the service's namespace) has the same device
    /// covering its path (or <paramref name="own"/> is null/empty: nothing to check against). Displayed entry: the first
    /// visible one with root "/", else the shortest visible mount point, else the shortest mount point (hidden).
    /// Ties go to file order.
    /// </summary>
    public static IReadOnlyList<Choice> Choose(IReadOnlyList<MountInfoEntry> host, IReadOnlyList<MountInfoEntry>? own)
    {
        var groups = new Dictionary<string, List<MountInfoEntry>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var e in host)
        {
            if (!RealFileSystems.Contains(e.FsType) || !e.IsReadWrite) continue;
            if (!groups.TryGetValue(e.Device, out var list))
            {
                groups[e.Device] = list = [];
                order.Add(e.Device);
            }
            list.Add(e);
        }

        var result = new List<Choice>();
        foreach (var device in order)
        {
            var mounts = groups[device];
            var visible = mounts.Where(m => IsVisible(own, m)).ToList();
            var chosen = visible.FirstOrDefault(m => m.Root == "/") ?? Shortest(visible) ?? Shortest(mounts)!;
            var docker = mounts.Any(m => m.MountPoint == DockerDir || m.MountPoint.StartsWith(DockerDir + "/", StringComparison.Ordinal));
            result.Add(new Choice(chosen, visible.Count > 0, mounts.Count - 1, docker, mounts.ConvertAll(m => m.MountPoint)));
        }
        return result;
    }

    private const string DockerDir = "/var/lib/docker";

    private static MountInfoEntry? Shortest(List<MountInfoEntry> list)
    {
        MountInfoEntry? best = null;
        foreach (var m in list)
            if (best is null || m.MountPoint.Length < best.MountPoint.Length) best = m;
        return best;
    }

    private static bool IsVisible(IReadOnlyList<MountInfoEntry>? own, MountInfoEntry m) =>
        own is not { Count: > 0 } || Covering(own, m.MountPoint)?.Device == m.Device;

    /// <summary>
    /// The mount of <paramref name="own"/> that covers <paramref name="path"/>: the longest mount point that is a
    /// path prefix at a '/' boundary; on a tie the last one in file order (later mounts stack on top). Null if none.
    /// </summary>
    public static MountInfoEntry? Covering(IReadOnlyList<MountInfoEntry> own, string path)
    {
        MountInfoEntry? found = null;
        foreach (var e in own)
        {
            if (!IsPrefix(e.MountPoint, path)) continue;
            if (found is null || e.MountPoint.Length >= found.MountPoint.Length) found = e;
        }
        return found;
    }

    private static bool IsPrefix(string mountPoint, string path)
    {
        if (mountPoint == "/") return true;
        if (!path.StartsWith(mountPoint, StringComparison.Ordinal)) return false;
        return path.Length == mountPoint.Length || path[mountPoint.Length] == '/';
    }
}
