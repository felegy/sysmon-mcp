namespace SysMon.Metrics;

/// <summary>One line of /proc/&lt;pid&gt;/mountinfo (proc(5)). Paths are already unescaped.</summary>
public sealed record MountInfoEntry(
    int Id, int ParentId, string Device, string Root, string MountPoint, string Options,
    string FsType, string Source, string SuperOptions)
{
    /// <summary>True if the per-mount options contain <c>rw</c>.</summary>
    public bool IsReadWrite
    {
        get
        {
            foreach (var o in Options.Split(','))
                if (o == "rw") return true;
            return false;
        }
    }
}
