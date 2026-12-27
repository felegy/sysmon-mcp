using System.Runtime.InteropServices;
using SysMon.Hooks;
using SysMon.Hosting;

namespace SysMon;

internal static class Program
{
    private const string Usage =
        "usage: sysmon-mcp [--http [ADDR]] | --check | --hook CLIENT EVENT | --version | --help\n"
        + "  (no arguments)   speak MCP over stdin/stdout\n"
        + "  --http [ADDR]    serve MCP over HTTP on tcp://IP:PORT or unix:///PATH (default tcp://127.0.0.1:8765)\n"
        + "  --check          print the health JSON once; exit 1 if critical\n"
        + "  --hook CLIENT EVENT  client hook: CLIENT is claude or copilot, EVENT is pre-tool-use or post-tool-use;\n"
        + "                   reads the hook JSON on stdin, asks the running service, prints one JSON object or nothing, always exits 0;\n"
        + "                   with --config FILE at the end the settings come from that root-owned file, not from the environment\n"
        + "  --version        print the version\n"
        + "  --help, -h       print this text\n"
        + "environment: SYSMON_LISTEN, SYSMON_SOCKET_MODE, SYSMON_TOKEN, SYSMON_ALLOWED_HOSTS, SYSMON_INTERVAL_MS, SYSMON_LOG_LEVEL, SYSMON_THRESHOLDS, SYSMON_DISK_EXCLUDE, SYSMON_DISK_CRITICAL, SYSMON_WATCH_CGROUPS, SYSMON_TOOLS, SYSMON_STATE_DIR (or systemd STATE_DIRECTORY)\n"
        + "hook environment or --config file: SYSMON_TOKEN_FILE, SYSMON_HOOK_TIMEOUT_MS, SYSMON_HOOK_EARLYOOM_TIMEOUT_MS, SYSMON_HOOK_HEAVY, SYSMON_HOOK_REPEAT_S";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            Console.Out.WriteLine($"sysmon-mcp {AppInfo.Version}");
            return 0;
        }

        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.Out.WriteLine(Usage);
            return 0;
        }

        if (args.Length == 1 && args[0] == "--check")
        {
            // Only these variables are read; the environment is never enumerated.
            return CheckCommand.Run("/", Environment.GetEnvironmentVariable("SYSMON_THRESHOLDS"),
                Console.Out, Console.Error, Environment.GetEnvironmentVariable("SYSMON_DISK_EXCLUDE"),
                Environment.GetEnvironmentVariable("SYSMON_WATCH_CGROUPS"), Environment.GetEnvironmentVariable("SYSMON_DISK_CRITICAL"));
        }

        if (args.Length > 0 && args[0] == "--hook")
        {
            // A bad hook command line must not fail a client's tool call either: usage on stderr, exit 0.
            if (!HookCommand.TryParseArgs(args, out var hookClient, out var hookEvent, out var hookConfig))
            {
                Console.Error.WriteLine("sysmon-mcp hook: expected --hook <claude|copilot> <pre-tool-use|post-tool-use> [--config /ABSOLUTE/FILE]");
                return 0;
            }

            return await HookCommand.RunAsync(hookClient, hookEvent, Console.OpenStandardInput(), Console.Out, Console.Error,
                Environment.GetEnvironmentVariable, TimeProvider.System, configFile: hookConfig).ConfigureAwait(false);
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

        using var host = new ServerHost(config, log, notifier: new SystemdNotifier(Environment.GetEnvironmentVariable, log));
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
