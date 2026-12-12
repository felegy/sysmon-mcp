using System.Diagnostics;

namespace SysMon.Metrics;

public class CommandRunner
{
    /// <summary>
    /// Service-manager variables that must not reach children. NOTIFY_SOCKET (the server reads it): a child that finds it
    /// can send sd_notify datagrams, which systemd rejects with NotifyAccess=main and logs ("reception only permitted
    /// for main PID"). WATCHDOG_USEC / WATCHDOG_PID: a child could ping or misjudge the watchdog. LISTEN_PID / LISTEN_FDS /
    /// LISTEN_FDNAMES: socket-activation hand-over meant for this process only. Nothing else is removed.
    /// </summary>
    public static readonly string[] ServiceManagerVariables =
        ["NOTIFY_SOCKET", "WATCHDOG_USEC", "WATCHDOG_PID", "LISTEN_PID", "LISTEN_FDS", "LISTEN_FDNAMES"];

    /// <summary>Removes <see cref="ServiceManagerVariables"/> from a child's environment block.</summary>
    public static void ScrubEnvironment(IDictionary<string, string?> environment)
    {
        foreach (var name in ServiceManagerVariables) environment.Remove(name);
    }

    /// <summary>Runs a command without a shell. Never throws: failures and timeouts yield Ok = false.</summary>
    public virtual CommandResult Run(string file, string[] args, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            ScrubEnvironment(psi.Environment);

            using var proc = Process.Start(psi);
            if (proc is null) return new CommandResult(false, "error: could not start process", NotRun: true);

            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(timeout))
            {
                proc.Kill(entireProcessTree: true);
                return new CommandResult(false, "error: timeout", NotRun: true);
            }

            // WaitForExit(TimeSpan) does not wait for the redirected streams to drain.
            proc.WaitForExit();
            var o = stdout.GetAwaiter().GetResult().Trim();
            var e = stderr.GetAwaiter().GetResult().Trim();
            return new CommandResult(proc.ExitCode == 0, o.Length > 0 ? o : e, Stderr: e);
        }
        catch (Exception e)
        {
            return new CommandResult(false, "error: " + e.Message, NotRun: true);
        }
    }
}
