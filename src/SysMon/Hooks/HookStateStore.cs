namespace SysMon.Hooks;

/// <summary>
/// The state file <c>$XDG_RUNTIME_DIR/sysmon-hook/&lt;client&gt;.json</c>, else <c>/tmp/sysmon-hook-&lt;uid&gt;/&lt;client&gt;.json</c>.
/// The directory is 0700 and must belong to the current user and not be group- or world-writable; otherwise there is
/// no state (no throttling) rather than a state somebody else could forge. Never throws.
/// </summary>
public sealed class HookStateStore
{
    private const int MaxBytes = 4096;
    private readonly string? _dir;
    private readonly string _file;

    public HookStateStore(HookClientKind client, string? xdgRuntimeDir, uint uid)
    {
        var dir = !string.IsNullOrEmpty(xdgRuntimeDir) && Path.IsPathRooted(xdgRuntimeDir)
            ? Path.Combine(xdgRuntimeDir, "sysmon-hook")
            : "/tmp/sysmon-hook-" + uid;
        _dir = Usable(dir, uid) ? dir : null;
        _file = Path.Combine(dir, client.ToString().ToLowerInvariant() + ".json");
    }

    private static bool Usable(string dir, uint uid)
    {
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (UnixOwner.Stat(dir) is not { IsDirectory: true } st || st.Uid != uid) return false;
            return (File.GetUnixFileMode(dir) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public HookState Load()
    {
        if (_dir is null) return HookState.Empty;
        try
        {
            using var fs = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[MaxBytes + 1];
            var n = fs.Read(buffer, 0, buffer.Length);
            return n is 0 or > MaxBytes ? HookState.Empty : HookState.FromJson(buffer.AsSpan(0, n));
        }
        catch (Exception)
        {
            return HookState.Empty;
        }
    }

    /// <summary>Temp file in the same directory, then rename: readers never see half a file.</summary>
    public void Save(HookState state)
    {
        if (_dir is null) return;
        var tmp = _file + "." + Environment.ProcessId + ".tmp";
        try
        {
            File.WriteAllBytes(tmp, state.ToJson());
            File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception)
        {
            try
            {
                File.Delete(tmp);
            }
            catch (Exception)
            {
            }
        }
    }
}
