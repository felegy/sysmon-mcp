using System.Diagnostics;

namespace SysMon.Metrics;

public class CommandRunner
{
    /// <summary>Runs a command without a shell. Never throws: failures and timeouts yield Ok = false.</summary>
    public virtual CommandResult Run(string file, string[] args, TimeSpan timeout)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);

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
            var output = o.Length > 0 ? o : stderr.GetAwaiter().GetResult().Trim();
            return new CommandResult(proc.ExitCode == 0, output);
        }
        catch (Exception e)
        {
            return new CommandResult(false, "error: " + e.Message, NotRun: true);
        }
    }
}
