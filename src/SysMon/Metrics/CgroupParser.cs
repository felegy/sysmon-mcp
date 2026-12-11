namespace SysMon.Metrics;

public static class CgroupParser
{
    private const int ShortIdLength = 12;

    /// <summary>
    /// Parses /proc/&lt;pid&gt;/cgroup. Prefers the cgroup v2 line ("0::/..."), otherwise the first line.
    /// ContainerId is the 64-hex-char container ID shortened to 12 chars, or null.
    /// </summary>
    public static CgroupInfo? Parse(string content)
    {
        string? first = null, v2 = null;
        foreach (var raw in content.AsSpan().EnumerateLines())
        {
            var line = raw.Trim();
            if (line.IsEmpty) continue;
            var path = PathOf(line);
            if (path is null) continue;
            first ??= path;
            if (line.StartsWith("0::", StringComparison.Ordinal)) { v2 = path; break; }
        }

        var chosen = v2 ?? first;
        return chosen is null ? null : new CgroupInfo(chosen, FindContainerId(chosen));
    }

    // "hierarchy-id:controllers:path"; the path may itself contain ':' so split only twice.
    private static string? PathOf(ReadOnlySpan<char> line)
    {
        var c1 = line.IndexOf(':');
        if (c1 < 0) return null;
        var c2 = line[(c1 + 1)..].IndexOf(':');
        if (c2 < 0) return null;
        return line[(c1 + 1 + c2 + 1)..].ToString();
    }

    // Recognized: docker-<id>.scope, /docker/<id>, cri-containerd-<id>.scope, libpod-<id>.scope, /kubepods/.../<id>.
    // All of them carry the ID as a whole path segment, optionally with a "<runtime>-" prefix and ".scope" suffix.
    private static string? FindContainerId(string path) => Identify(path)?.Id;

    /// <summary>
    /// Container ID (12 chars) and runtime of a cgroup path, or null. Runtime by prefix: docker-/docker/ = "docker",
    /// *containerd-* = "containerd", libpod- = "podman", crio- = "crio"; an unprefixed ID under kubepods = "kubernetes".
    /// </summary>
    public static ContainerRef? Identify(string path)
    {
        var inKubepods = path.Contains("kubepods", StringComparison.Ordinal);
        ContainerRef? found = null;

        foreach (var range in path.AsSpan().Split('/'))
        {
            var segment = path.AsSpan()[range];
            if (segment.EndsWith(".scope", StringComparison.Ordinal)) segment = segment[..^".scope".Length];

            var dash = segment.LastIndexOf('-');
            var candidate = dash >= 0 ? segment[(dash + 1)..] : segment;
            var prefix = dash >= 0 ? segment[..dash] : default;

            if (!IsContainerId(candidate)) continue;
            string? runtime = null;
            if (dash < 0)
            {
                if (path.StartsWith("/docker/", StringComparison.Ordinal)) runtime = "docker";
                else if (inKubepods) runtime = "kubernetes";
            }
            else if (prefix.EndsWith("docker", StringComparison.Ordinal)) runtime = "docker";
            else if (prefix.EndsWith("containerd", StringComparison.Ordinal)) runtime = "containerd";
            else if (prefix.EndsWith("libpod", StringComparison.Ordinal)) runtime = "podman";
            else if (prefix.EndsWith("crio", StringComparison.Ordinal)) runtime = "crio";
            if (runtime is not null) found = new ContainerRef(candidate[..ShortIdLength].ToString(), runtime);
        }

        return found;
    }

    private static bool IsContainerId(ReadOnlySpan<char> s)
    {
        if (s.Length != 64) return false;
        foreach (var ch in s)
            if (!char.IsAsciiHexDigitLower(ch)) return false;
        return true;
    }
}
