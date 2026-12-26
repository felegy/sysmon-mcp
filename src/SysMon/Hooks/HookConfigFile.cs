using System.Text;

namespace SysMon.Hooks;

/// <summary>
/// The settings file named by <c>--hook ... --config FILE</c>. The client's environment is not trustworthy: a project can set it
/// (<c>env</c> in <c>.claude/settings.json</c>) and so redirect the hook, token included, or turn its refusals off. With
/// <c>--config</c> the environment is ignored and the settings come from this file alone, which must belong to root and be
/// writable by nobody else. A missing file means the defaults.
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

    /// <summary>A lookup like getenv over the file. Throws <see cref="HookException"/> when the file cannot be trusted or read.</summary>
    public static Func<string, string?> Load(string path, uint owner = 0)
    {
        if (!Path.IsPathRooted(path)) throw new HookException("--config needs an absolute path");
        if (!File.Exists(path)) return static _ => null;
        if (UnixOwner.StatFile(path) is not { } st || st.Uid != owner || (st.Mode & 0x12) != 0) // 0022: group or others may write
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

    // systemd accepts a quoted value in an EnvironmentFile, and on Kairos the lines are copied from one.
    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1] : value;
}
