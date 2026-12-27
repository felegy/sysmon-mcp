using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;

namespace SysMon;

/// <summary>The <c>--check</c> one-shot: print the health JSON once, exit 1 if critical.</summary>
internal static class CheckCommand
{
    public static int Run(string procRoot, string? thresholdsSpec, TextWriter stdout, TextWriter stderr, string? diskExcludeSpec = null, string? watchSpec = null,
        string? diskCriticalSpec = null)
    {
        var (thresholds, errors) = Thresholds.Parse(thresholdsSpec);
        foreach (var error in errors) stderr.WriteLine(error);

        var (exclusion, exclusionErrors) = MountPatterns.Parse("SYSMON_DISK_EXCLUDE", diskExcludeSpec, MountPatterns.Excluded);
        foreach (var error in exclusionErrors) stderr.WriteLine(error);
        if (exclusionErrors.Count > 0) exclusion = MountPatterns.Excluded;

        var (critical, criticalErrors) = MountPatterns.Parse("SYSMON_DISK_CRITICAL", diskCriticalSpec, MountPatterns.Critical);
        foreach (var error in criticalErrors) stderr.WriteLine(error);
        if (criticalErrors.Count > 0) critical = MountPatterns.Critical;

        var (watched, watchWarnings) = WatchedCgroup.ParseList(watchSpec);
        foreach (var warning in watchWarnings) stderr.WriteLine(warning);

        var sampler = new Sampler(new MetricsReader(new ProcFs(procRoot), diskExclusion: exclusion, diskCritical: critical), TimeProvider.System, watched: watched);
        var report = new HealthService(sampler, thresholds, monitor: null).Check();

        stdout.Write(System.Text.Encoding.UTF8.GetString(JsonOut.Write(w => Protocol.Payloads.HealthPayload.Write(w, report))));
        stdout.Write('\n');
        stdout.Flush();
        return report.Status == HealthStatus.Critical ? 1 : 0;
    }
}
