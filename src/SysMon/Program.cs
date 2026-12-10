using System.Runtime.InteropServices;
using SysMon.Hosting;

namespace SysMon;

internal static class Program
{
    private const string Usage =
        "usage: sysmon-mcp [--http [ADDR]] | --check | --version\n"
        + "  (no arguments)   speak MCP over stdin/stdout\n"
        + "  --http [ADDR]    serve MCP over HTTP on tcp://IP:PORT or unix:///PATH (default tcp://127.0.0.1:8765)\n"
        + "  --check          print the health JSON once; exit 1 if critical\n"
        + "  --version        print the version\n"
        + "environment: SYSMON_LISTEN, SYSMON_SOCKET_MODE, SYSMON_TOKEN, SYSMON_INTERVAL_MS, SYSMON_LOG_LEVEL, SYSMON_THRESHOLDS";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.Out.WriteLine($"sysmon-mcp {AppInfo.Version}");
            return 0;
        }

        if (args.Length == 1 && args[0] == "--check")
        {
            // Only this one variable is read; the environment is never enumerated.
            return CheckCommand.Run("/", Environment.GetEnvironmentVariable("SYSMON_THRESHOLDS"),
                Console.Out, Console.Error);
        }

        var (config, errors) = SysMonConfig.Load(args, Environment.GetEnvironmentVariable);
        if (config is null)
        {
            foreach (var error in errors) Console.Error.WriteLine("error: " + error);
            Console.Error.WriteLine(Usage);
            return 2;
        }

        var log = new Log(Console.Error, config.LogLevel);
        using var stop = new CancellationTokenSource();
        using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; Cancel(stop); });
        using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; Cancel(stop); });

        var host = new ServerHost(config, log, notifier: new SystemdNotifier(Environment.GetEnvironmentVariable, log));
        return await host.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), stop.Token).ConfigureAwait(false);
    }

    private static void Cancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
