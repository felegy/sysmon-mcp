namespace SysMon.Metrics;

public static class CgroupParser
{
    private const int ShortIdLength = 12;

    /// <summary>
    /// Parses /proc/&lt;pid&gt;/cgroup. Prefers the cgroup v2 line ("0::/..."), otherwise the first line.
    /// ContainerId is the 64-hex-char container ID shortened to 12 chars, "build:&lt;buildid&gt;" for a BuildKit RUN step
    /// (the same id as its row in the containers tool), or null.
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

    /// <summary>The container id (<see cref="Parse"/> rules: 12 chars, or "build:&lt;buildid&gt;") of a cgroup path, or null.</summary>
    public static string? ContainerIdOf(string? path) => string.IsNullOrEmpty(path) ? null : FindContainerId(path);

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
    // A BuildKit RUN step has a path segment "<slice>:docker:<buildid>" (see IdentifyBuild) and yields "build:<buildid>".
    // If a path holds both kinds, the one in the last (deepest) segment wins, like among container segments.
    private static string? FindContainerId(string path)
    {
        var container = Identify(path)?.Id;
        string? build = null;
        var buildEnd = 0;
        foreach (var range in path.AsSpan().Split('/'))
        {
            var id = IdentifyBuild(path[range]);
            if (id is null) continue;
            build = "build:" + id;
            buildEnd = range.End.Value;
        }

        if (build is null) return container;
        // A container segment after the last build segment is deeper, so it wins.
        return Identify(path[..buildEnd])?.Id != container ? container : build;
    }

    /// <summary>
    /// The systemd unit a cgroup path belongs to: its last segment that ends in ".service" or ".scope"
    /// (docker-&lt;id&gt;.scope, session-3.scope, claude-rc.service), or null.
    /// </summary>
    public static string? Unit(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        string? unit = null;
        foreach (var range in path.AsSpan().Split('/'))
        {
            var segment = path.AsSpan()[range];
            if (segment.EndsWith(".service", StringComparison.Ordinal) || segment.EndsWith(".scope", StringComparison.Ordinal))
                unit = segment.ToString();
        }
        return unit;
    }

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

    /// <summary>
    /// BuildKit RUN steps (Docker with the systemd cgroup driver) get a transient cgroup named
    /// "&lt;slice&gt;:docker:&lt;buildid&gt;", e.g. system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m. Takes a single directory name and
    /// returns the build id (20 to 32 lowercase letters or digits), or null. Only the prefix "docker" is accepted.
    /// </summary>
    public static string? IdentifyBuild(string directoryName)
    {
        var parts = directoryName.Split(':');
        if (parts.Length != 3 || parts[0].Length == 0 || parts[1] != "docker") return null;
        var id = parts[2];
        if (id.Length is < 20 or > 32) return null;
        foreach (var ch in id)
            if (!char.IsAsciiDigit(ch) && !char.IsAsciiLetterLower(ch)) return null;
        return id;
    }

    private static bool IsContainerId(ReadOnlySpan<char> s)
    {
        if (s.Length != 64) return false;
        foreach (var ch in s)
            if (!char.IsAsciiHexDigitLower(ch)) return false;
        return true;
    }
}
