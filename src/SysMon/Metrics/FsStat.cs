namespace SysMon.Metrics;

/// <summary>statvfs numbers (block counts in units of <see cref="FragmentSize"/>), or a failure with an error name.</summary>
public sealed record FsStat(ulong FragmentSize, ulong Blocks, ulong BlocksAvail, ulong Files, ulong FilesAvail, string? Error = null)
{
    public static FsStat Failed(string error) => new(0, 0, 0, 0, 0, error);
}
