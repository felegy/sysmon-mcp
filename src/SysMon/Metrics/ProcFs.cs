using System.Globalization;

namespace SysMon.Metrics;

/// <summary>Read access to /proc and /sys under an injectable root (the root is a constructor parameter only).</summary>
public sealed class ProcFs(string root = "/")
{
    private readonly string _root = root;

    /// <summary>File content, or null if it cannot be read (missing, vanished PID, no permission).</summary>
    public string? ReadText(string relativePath)
    {
        try
        {
            return File.ReadAllText(Path.Combine(_root, relativePath.TrimStart('/')));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Numeric entries of /proc, i.e. the PIDs.</summary>
    public IEnumerable<int> Pids()
    {
        foreach (var name in ListNames("proc", "*"))
            if (int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                yield return pid;
    }

    public bool FileExists(string relativePath) => File.Exists(Path.Combine(_root, relativePath.TrimStart('/')));

    public bool DirectoryExists(string relativePath) => Directory.Exists(Path.Combine(_root, relativePath.TrimStart('/')));

    /// <summary>True if the directory has at least one entry (symlinks included); false if empty, missing or unreadable.</summary>
    public bool HasEntries(string relativeDir)
    {
        try
        {
            return new DirectoryInfo(Path.Combine(_root, relativeDir.TrimStart('/'))).EnumerateFileSystemInfos().Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Names of the real subdirectories (symlinks skipped) of a directory, sorted ordinally; empty on any error.</summary>
    public IReadOnlyList<string> SubDirectories(string relativeDir)
    {
        var names = new List<string>();
        try
        {
            foreach (var entry in new DirectoryInfo(Path.Combine(_root, relativeDir.TrimStart('/'))).EnumerateDirectories())
                if (entry.LinkTarget is null && (entry.Attributes & FileAttributes.ReparsePoint) == 0) names.Add(entry.Name);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // directory missing, vanished or unreadable: no entries
        }
        names.Sort(StringComparer.Ordinal);
        return names;
    }

    /// <summary>Names (zram0, zram1, ...) of /sys/block/zram*, sorted ordinally.</summary>
    public IEnumerable<string> ZramDevices() =>
        ListNames("sys/block", "zram*").OrderBy(n => n, StringComparer.Ordinal);

    private List<string> ListNames(string relativeDir, string pattern)
    {
        var names = new List<string>();
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(Path.Combine(_root, relativeDir), pattern))
                names.Add(Path.GetFileName(entry));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // directory missing or unreadable: no entries
        }
        return names;
    }
}
