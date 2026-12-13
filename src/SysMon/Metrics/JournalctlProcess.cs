using System.Diagnostics;

namespace SysMon.Metrics;

/// <summary>
/// The real <c>journalctl ... -f --no-pager -o short-iso</c> child (no shell, scrubbed environment): <see cref="Start"/>
/// follows the earlyoom unit (<c>-u earlyoom -n 50</c>), <see cref="StartKernel"/> the kernel messages of this boot
/// (<c>-k -n 200</c>).
/// </summary>
public sealed class JournalctlProcess : IJournalProcess
{
    private readonly Process _proc;

    private volatile bool _noAccess;

    private JournalctlProcess(Process proc) => _proc = proc;

    public bool NoAccess => _noAccess;

    public event Action? NoAccessDetected;

    /// <summary>Starts the earlyoom child. Throws when it cannot be started (journalctl missing, no permission to exec).</summary>
    public static IJournalProcess? Start() => Start(["-u", "earlyoom", "-n", "50", "-f", "--no-pager", "-o", "short-iso"]);

    /// <summary>Starts the kernel child (the last 200 kernel messages of this boot, then new ones).</summary>
    public static IJournalProcess? StartKernel() => Start(["-k", "-n", "200", "-f", "--no-pager", "-o", "short-iso"]);

    private static JournalctlProcess? Start(string[] args)
    {
        var psi = new ProcessStartInfo("journalctl") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        CommandRunner.ScrubEnvironment(psi.Environment);

        var proc = Process.Start(psi);
        if (proc is null) return null;
        var result = new JournalctlProcess(proc);
        // stderr must be drained or a chatty child would block on a full pipe; only the no-access notice is used.
        proc.ErrorDataReceived += (_, e) => result.OnErrorLine(e.Data);
        proc.BeginErrorReadLine();
        return result;
    }

    private void OnErrorLine(string? line)
    {
        if (_noAccess || !JournalAccess.IsDenied(line)) return;
        _noAccess = true;
        try
        {
            NoAccessDetected?.Invoke();
        }
        catch (Exception)
        {
            // A failing subscriber must not break the stderr reader.
        }
    }

    public Task<string?> ReadLineAsync(CancellationToken ct) => _proc.StandardOutput.ReadLineAsync(ct).AsTask();

    public void Kill()
    {
        try
        {
            if (!_proc.HasExited) _proc.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone.
        }
    }

    public void Dispose()
    {
        Kill();
        try
        {
            _proc.WaitForExit(1000); // reap the child so it does not linger as a zombie
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        _proc.Dispose();
    }
}
