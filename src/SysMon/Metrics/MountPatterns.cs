namespace SysMon.Metrics;

/// <summary>
/// A set of mount points, for SYSMON_DISK_EXCLUDE and SYSMON_DISK_CRITICAL. A pattern is an absolute path matched exactly
/// (a trailing '/' is ignored), or <c>/dir/*</c>, which matches everything below <c>/dir</c> but not <c>/dir</c> itself.
/// </summary>
public sealed class MountPatterns
{
    /// <summary>
    /// Do not count for health, <c>peaks</c> and the <c>health</c> disk list (the <c>disk</c> tool still lists them, flagged
    /// <c>excluded</c>): small system partitions that ordinary work does not fill.
    /// </summary>
    public static readonly MountPatterns Excluded = new(["/oem", "/boot", "/boot/efi", "/boot/efi/*"]);

    /// <summary>A disk mounted at one of these can turn health critical: the system, container data and home directories. Other disks only warn.</summary>
    public static readonly MountPatterns Critical = new(["/", "/home", "/home/*", "/root", "/tmp", "/var", "/var/*", "/usr", "/usr/*", "/opt", "/srv"]);

    public static readonly MountPatterns None = new([]);

    private readonly HashSet<string> _exact = new(StringComparer.Ordinal);
    private readonly List<string> _below = [];

    private MountPatterns(IReadOnlyList<string> patterns)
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

    public bool Matches(string mountPoint)
    {
        var path = Trim(mountPoint);
        if (_exact.Contains(path)) return true;
        foreach (var prefix in _below)
            if (mountPoint.StartsWith(prefix, StringComparison.Ordinal) && mountPoint.Length > prefix.Length) return true;
        return false;
    }

    /// <summary>
    /// Parses the comma-separated list of the variable <paramref name="name"/>. Null: the default. Empty or blank: no mount. Empty items (a trailing
    /// comma) are skipped; an item that is not an absolute path is an error. Never throws.
    /// </summary>
    public static (MountPatterns Value, IReadOnlyList<string> Errors) Parse(string name, string? spec, MountPatterns fallback)
    {
        if (spec is null) return (fallback, []);

        var errors = new List<string>();
        var patterns = new List<string>();
        foreach (var raw in spec.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            if (item[0] != '/' || item.Contains('\0'))
            {
                errors.Add($"{name} entry '{item}' is not an absolute path");
                continue;
            }

            var wildcard = item.EndsWith("/*", StringComparison.Ordinal);
            var normal = Trim(wildcard ? item[..^2] : item);
            patterns.Add(wildcard ? (normal == "/" ? "/*" : normal + "/*") : normal);
        }
        return (patterns.Count == 0 ? None : new MountPatterns(patterns), errors);
    }

    private static string Trim(string path)
    {
        var t = path.TrimEnd('/');
        return t.Length == 0 && path.Length > 0 ? "/" : t;
    }
}
