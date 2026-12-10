namespace SysMon.Metrics;

public interface IFsStats
{
    /// <summary>Filesystem numbers of the mount at <paramref name="path"/>. Null or a failed <see cref="FsStat"/> on error; never throws.</summary>
    FsStat? Stat(string path);
}
