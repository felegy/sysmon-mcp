using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;

namespace SysMon;

/// <summary>The <c>--check</c> one-shot: print the health JSON once, exit 1 if critical.</summary>
internal static class CheckCommand
{
    public static int Run(string procRoot, string? thresholdsSpec, TextWriter stdout, TextWriter stderr)
    {
        var (thresholds, errors) = Thresholds.Parse(thresholdsSpec);
        foreach (var error in errors) stderr.WriteLine(error);

        var sampler = new Sampler(new MetricsReader(new ProcFs(procRoot)), TimeProvider.System);
        var report = new HealthService(sampler, thresholds, monitor: null).Check();

        stdout.Write(System.Text.Encoding.UTF8.GetString(JsonOut.Write(w => Protocol.Payloads.HealthPayload.Write(w, report))));
        stdout.Write('\n');
        stdout.Flush();
        return report.Status == HealthStatus.Critical ? 1 : 0;
    }
}
