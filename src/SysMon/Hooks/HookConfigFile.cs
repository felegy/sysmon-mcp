using System.Text;

namespace SysMon.Hooks;

/// <summary>
/// The settings file named by <c>--hook ... --config FILE</c>. The client's environment is not trustworthy: a project can set it
/// (<c>env</c> in <c>.claude/settings.json</c>) and so redirect the hook, token included, or turn its refusals off. With
/// <c>--config</c> the environment is ignored and the settings come from this file alone, which must belong to root and be
/// writable by nobody else. A missing file means the defaults. In a sandbox's user namespace that does not map root
/// (bubblewrap maps only the agent) the kernel shows root's files as the overflow uid; there that uid counts as root
/// (<see cref="IsTrustedOwner"/>).
/// Format: <c>NAME=value</c> lines, blank lines and <c>#</c> comments. The token itself does not belong here (the file may be
/// world-readable), only <c>SYSMON_TOKEN_FILE</c>.
/// </summary>
public static class HookConfigFile
{
    private const int MaxBytes = 16 * 1024;

    private static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "SYSMON_LISTEN", "SYSMON_TOKEN_FILE", "SYSMON_HOOK_TIMEOUT_MS", "SYSMON_HOOK_EARLYOOM_TIMEOUT_MS",
        "SYSMON_HOOK_HEAVY", "SYSMON_HOOK_REPEAT_S",
    };

    private const string UidMapFile = "/proc/self/uid_map";
    private const string OverflowUidFile = "/proc/sys/kernel/overflowuid";
    private const uint DefaultOverflowUid = 65534;

    /// <summary>A lookup like getenv over the file. Throws <see cref="HookException"/> when the file cannot be trusted or read.</summary>
    public static Func<string, string?> Load(string path, uint owner = 0) => Load(path, owner, ReadKernelFile);

    /// <summary>The same, with the kernel files (<c>/proc/self/uid_map</c>, <c>/proc/sys/kernel/overflowuid</c>) read through
    /// <paramref name="readKernelFile"/> (null when missing).</summary>
    public static Func<string, string?> Load(string path, uint owner, Func<string, string?> readKernelFile)
    {
        if (!Path.IsPathRooted(path)) throw new HookException("--config needs an absolute path");
        if (!File.Exists(path)) return static _ => null;
        if (UnixOwner.StatFile(path) is not { } st || !IsTrustedOwner(st.Uid, owner, readKernelFile) || (st.Mode & 0x12) != 0) // 0022: group or others may write
            throw new HookException("the --config file must be a regular file that belongs to root and that only root can write");

        string text;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[MaxBytes + 1];
            var n = fs.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (n > MaxBytes) throw new HookException("the --config file is larger than 16 KiB");
            text = Encoding.UTF8.GetString(buffer, 0, n);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new HookException("cannot read the --config file");
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0 || line[0] == '#') continue;
            var name = line[..eq].TrimEnd();
            if (Names.Contains(name)) values[name] = Unquote(line[(eq + 1)..].Trim());
        }

        return name => values.GetValueOrDefault(name);
    }

    /// <summary>
    /// True if a file owned by <paramref name="fileUid"/> counts as owned by <paramref name="owner"/>: the same uid, or the
    /// overflow uid when no id of the current user namespace is <paramref name="owner"/> (an agent sandbox such as
    /// bubblewrap maps only the agent's own uid, so root's files show as "nobody" there). Only the inside ids of the
    /// uid_map count: bubblewrap nests namespaces, so its outside ids belong to an intermediate namespace, not the host.
    /// The overflow uid is accepted only if no id of the namespace is the overflow uid, so a file of the caller can
    /// never pass for root's; the mode check stays. Without a readable uid_map nothing but <paramref name="owner"/>
    /// itself is accepted.
    /// </summary>
    public static bool IsTrustedOwner(uint fileUid, uint owner, Func<string, string?> readKernelFile)
    {
        if (fileUid == owner) return true;
        if (ParseUidMap(readKernelFile(UidMapFile)) is not { Count: > 0 } map) return false;
        var overflow = uint.TryParse(readKernelFile(OverflowUidFile)?.Trim(), out var o) ? o : DefaultOverflowUid;
        if (fileUid != overflow) return false;
        return !map.Any(r => Covers(r, owner)) && !map.Any(r => Covers(r, overflow));
    }

    private static bool Covers((uint Inside, uint Outside, uint Count) range, uint id) => id >= range.Inside && id - range.Inside < range.Count;

    // uid_map lines: "<first id inside> <first id outside> <count>"; null or no valid line: unknown
    private static List<(uint Inside, uint Outside, uint Count)>? ParseUidMap(string? text)
    {
        if (text is null) return null;
        var ranges = new List<(uint, uint, uint)>();
        foreach (var line in text.Split('\n'))
        {
            var f = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 3 && uint.TryParse(f[0], out var inside) && uint.TryParse(f[1], out var outside) && uint.TryParse(f[2], out var count) && count > 0)
                ranges.Add((inside, outside, count));
        }

        return ranges;
    }

    private static string? ReadKernelFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // systemd accepts a quoted value in an EnvironmentFile, and on Kairos the lines are copied from one.
    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;
}
