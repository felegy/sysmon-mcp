using System.Security.Cryptography;
using System.Text;

namespace SysMon.Hooks;

/// <summary>
/// The state file <c>$XDG_RUNTIME_DIR/sysmon-hook/&lt;client&gt;-&lt;session&gt;.json</c>, or the same under
/// <c>/tmp/sysmon-hook-&lt;uid&gt;/</c> if there is no runtime directory or it cannot be written, as in a sandbox that mounts it
/// read-only. One file per client session, so parallel sessions do not swallow each other's warnings and
/// kill explanations; the session part is a hash, because the id comes from the client. A subagent has a context of its own, so
/// its id adds a second hash (<c>&lt;client&gt;-&lt;session&gt;-a&lt;agent&gt;.json</c>). Without a session id all runs of the
/// client share <c>&lt;client&gt;.json</c>. Files not written for <see cref="KeepFor"/> are removed when a session starts one.
/// The directory is 0700 and must belong to the current user and not be group- or world-writable; otherwise there is
/// no state (no throttling) rather than a state somebody else could forge. The same check applies to both places, and a
/// directory that fails it is not replaced by the other one. Never throws.
/// </summary>
public sealed class HookStateStore
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(2);
    private const int MaxBytes = 4096;
    private readonly string? _dir;
    private readonly string _file;

    public HookStateStore(HookClientKind client, string? xdgRuntimeDir, uint uid, string? sessionId = null, string? agentId = null,
        string? fallbackDir = null)
    {
        fallbackDir ??= "/tmp/sysmon-hook-" + uid;
        var dir = !string.IsNullOrEmpty(xdgRuntimeDir) && Path.IsPathRooted(xdgRuntimeDir)
            ? Path.Combine(xdgRuntimeDir, "sysmon-hook")
            : fallbackDir;
        var check = Check(dir, uid);
        if (check == DirCheck.NotWritable && dir != fallbackDir)
        {
            dir = fallbackDir;
            check = Check(dir, uid);
        }

        _dir = check == DirCheck.Usable ? dir : null;
        _file = Path.Combine(dir, client.ToString().ToLowerInvariant() + Suffix("-", sessionId) + Suffix("-a", agentId) + ".json");
    }

    private static string Suffix(string prefix, string? id) =>
        string.IsNullOrEmpty(id) ? "" : prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)).AsSpan(0, 8));

    private enum DirCheck
    {
        Usable,
        NotWritable, // missing and cannot be created, or ours but read-only
        Untrusted, // not a real directory, of somebody else, or writable by others
    }

    private static DirCheck Check(string dir, uint uid)
    {
        try
        {
            if (!Directory.Exists(dir)) Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception)
        {
            return DirCheck.NotWritable;
        }

        try
        {
            if (UnixOwner.Stat(dir) is not { IsDirectory: true } st || st.Uid != uid) return DirCheck.Untrusted;
            if ((File.GetUnixFileMode(dir) & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0) return DirCheck.Untrusted;
            return UnixOwner.CanWriteInto(dir) ? DirCheck.Usable : DirCheck.NotWritable;
        }
        catch (Exception)
        {
            return DirCheck.Untrusted;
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

    private static void RemoveOld(string dir)
    {
        var limit = DateTime.UtcNow - KeepFor;
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < limit) File.Delete(file);
            }
            catch (Exception)
            {
                // best effort; another session may be removing it too
            }
        }
    }

    /// <summary>Temp file in the same directory, then rename: readers never see half a file.</summary>
    public void Save(HookState state)
    {
        if (_dir is null) return;
        var tmp = _file + "." + Environment.ProcessId + ".tmp";
        try
        {
            if (!File.Exists(_file)) RemoveOld(_dir);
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
