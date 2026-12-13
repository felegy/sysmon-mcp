namespace SysMon.Metrics;

/// <summary>
/// A cgroup the operator asked to watch (SYSMON_WATCH_CGROUPS): its absolute path below the cgroup2 root and a display
/// name (the last path segment, or "/" for the root).
/// </summary>
public sealed record WatchedCgroup(string Path, string Name)
{
    /// <summary>
    /// Parses the comma-separated list. An item is an absolute cgroup path (starts with "/"; empty segments are dropped,
    /// "." and ".." are rejected) or a systemd slice name that expands the systemd way ("user-1001.slice" is
    /// "/user.slice/user-1001.slice", "-.slice" is the root). Anything else gets one warning and is skipped. Duplicates
    /// (after expansion) are kept once. Never throws.
    /// </summary>
    public static (IReadOnlyList<WatchedCgroup> Items, IReadOnlyList<string> Warnings) ParseList(string? spec)
    {
        var items = new List<WatchedCgroup>();
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(spec)) return (items, warnings);

        foreach (var raw in spec.Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            var parsed = ParseItem(item, out var problem);
            if (parsed is null)
            {
                warnings.Add($"SYSMON_WATCH_CGROUPS item '{item}': {problem}; ignored");
                continue;
            }
            if (!items.Any(i => i.Path == parsed.Path)) items.Add(parsed);
        }
        return (items, warnings);
    }

    private static WatchedCgroup? ParseItem(string item, out string problem)
    {
        problem = "";
        foreach (var c in item)
        {
            if (c is '\0' || char.IsControl(c) || char.IsWhiteSpace(c))
            {
                problem = "contains whitespace or control characters";
                return null;
            }
        }

        if (item[0] == '/')
        {
            var segments = new List<string>();
            foreach (var s in item.Split('/'))
            {
                if (s.Length == 0) continue;
                if (s is "." or "..")
                {
                    problem = "contains a '.' or '..' segment";
                    return null;
                }
                segments.Add(s);
            }
            return segments.Count == 0 ? new WatchedCgroup("/", "/") : new WatchedCgroup("/" + string.Join('/', segments), segments[^1]);
        }

        if (!item.EndsWith(".slice", StringComparison.Ordinal))
        {
            problem = "neither an absolute cgroup path nor a slice name (x.slice)";
            return null;
        }
        if (item == "-.slice") return new WatchedCgroup("/", "-.slice");
        if (item.Contains('/') || item.Contains(".."))
        {
            problem = "not a valid slice name";
            return null;
        }

        var parts = item[..^".slice".Length].Split('-');
        if (parts.Any(p => p.Length == 0))
        {
            problem = "not a valid slice name (empty part between dashes)";
            return null;
        }

        var path = new System.Text.StringBuilder();
        for (var i = 0; i < parts.Length; i++)
            path.Append('/').Append(string.Join('-', parts.Take(i + 1))).Append(".slice");
        return new WatchedCgroup(path.ToString(), item);
    }
}
