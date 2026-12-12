namespace SysMon.Metrics;

/// <summary>
/// Mount points that do not count for health, <c>peaks</c> and the <c>health</c> disk list (the <c>disk</c> tool still
/// lists them, flagged <c>excluded</c>). A pattern is an absolute path matched exactly (a trailing '/' is ignored), or
/// <c>/dir/*</c>, which matches everything below <c>/dir</c> but not <c>/dir</c> itself. The default excludes the small
/// system partitions <c>/oem</c> and <c>/boot/efi</c> (and anything under it).
/// </summary>
public sealed class DiskExclusion
{
    public static readonly DiskExclusion Default = new(["/oem", "/boot/efi", "/boot/efi/*"]);

    public static readonly DiskExclusion None = new([]);

    private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
    private readonly List<string> _below = [];

    private DiskExclusion(IReadOnlyList<string> patterns)
    {
        Patterns = patterns;
        foreach (var p in patterns)
        {
            if (p.EndsWith("/*", StringComparison.Ordinal)) _below.Add(p[..^1]);
            else _exact.Add(p);
        }
    }

    /// <summary>The normalised patterns, in the order given.</summary>
    public IReadOnlyList<string> Patterns { get; }

    public bool IsExcluded(string mountPoint)
    {
        var path = Trim(mountPoint);
        if (_exact.Contains(path)) return true;
        foreach (var prefix in _below)
            if (mountPoint.StartsWith(prefix, StringComparison.Ordinal) && mountPoint.Length > prefix.Length) return true;
        return false;
    }

    /// <summary>
    /// Parses a comma-separated list. Null: the default. Empty or blank: nothing is excluded. Empty items (a trailing
    /// comma) are skipped; an item that is not an absolute path is an error. Never throws.
    /// </summary>
    public static (DiskExclusion Value, IReadOnlyList<string> Errors) Parse(string? spec)
    {
        if (spec is null) return (Default, []);

        var errors = new List<string>();
        var patterns = new List<string>();
        foreach (var raw in spec.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            if (item[0] != '/' || item.Contains('\0'))
            {
                errors.Add($"SYSMON_DISK_EXCLUDE entry '{item}' is not an absolute path");
                continue;
            }

            var wildcard = item.EndsWith("/*", StringComparison.Ordinal);
            var normal = Trim(wildcard ? item[..^2] : item);
            patterns.Add(wildcard ? (normal == "/" ? "/*" : normal + "/*") : normal);
        }
        return (patterns.Count == 0 ? None : new DiskExclusion(patterns), errors);
    }

    private static string Trim(string path)
    {
        var t = path.TrimEnd('/');
        return t.Length == 0 && path.Length > 0 ? "/" : t;
    }
}
