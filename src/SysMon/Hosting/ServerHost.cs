using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Push;
using SysMon.Transports;

namespace SysMon.Hosting;

/// <summary>Builds the whole service graph once from the configuration and runs it until it is told to stop.</summary>
public sealed class ServerHost
{
    private static readonly TimeSpan MonitorStopWait = TimeSpan.FromSeconds(2);

    private readonly SysMonConfig _config;
    private readonly Log _log;

    public HealthMonitor Monitor { get; }

    public HealthService Health { get; }

    public McpServer Server { get; }

    public SubscriberHub Hub { get; }

    public ServerHost(SysMonConfig config, Log log, string procRoot = "/")
    {
        _config = config;
        _log = log;

        var reader = new MetricsReader(new ProcFs(procRoot));
        var sampler = new Sampler(reader, TimeProvider.System);
        var interval = TimeSpan.FromMilliseconds(config.IntervalMs);
        var peaks = new PeakRing(PeakRing.CapacityFor(interval, PeakRing.MaxWindow));

        Monitor = new HealthMonitor(sampler.Take, config.Thresholds, peaks, TimeProvider.System,
            onError: ex => log.Warn("monitor error", ("error", ex.Message)));
        Health = new HealthService(sampler, config.Thresholds, Monitor);
        var tools = ToolRegistry.Create(reader, new EarlyOomReader(new CommandRunner()), Health, Monitor, TimeProvider.System);
        Server = new McpServer(tools, Health, AppInfo.Version);
        Hub = new SubscriberHub(log);
        Monitor.Changed += Hub.OnChanged;
    }

    /// <summary>
    /// Runs the configured transport until <paramref name="stop"/> is cancelled (SIGTERM/SIGINT) or, in stdio mode,
    /// stdin reaches EOF. Returns the process exit code.
    /// </summary>
    public async Task<int> RunAsync(Stream stdin, Stream stdout, CancellationToken stop)
    {
        _log.Info("starting",
            ("version", AppInfo.Version),
            ("mode", _config.Mode == RunMode.Http ? "http" : "stdio"),
            ("listen", _config.Listen?.ToString()),
            ("interval_ms", _config.IntervalMs),
            ("log_level", _config.LogLevel.ToString().ToLowerInvariant()),
            ("token", _config.Token is null ? "unset" : "set"));
        foreach (var warning in _config.Warnings) _log.Warn("configuration", ("detail", warning));

        using var monitorStop = new CancellationTokenSource();
        var monitorTask = Monitor.RunAsync(TimeSpan.FromMilliseconds(_config.IntervalMs), monitorStop.Token);

        // Step 1 of the shutdown: every subscriber gets its graceful ending as soon as a stop is requested.
        using var onStop = stop.Register(() => Hub.CompleteAll(EndReason.Shutdown));

        var exit = 0;
        try
        {
            // Step 2: the transport flushes the endings (it waits at most 2 s) and returns.
            if (_config.Mode == RunMode.Stdio)
            {
                using var transport = new StdioTransport(stdin, stdout, Server, Hub, _log);
                await transport.RunAsync(stop).ConfigureAwait(false);
            }
            else
                exit = await RunHttpAsync(stop).ConfigureAwait(false);
        }
        finally
        {
            Hub.CompleteAll(EndReason.Shutdown);

            // Step 3: stop the monitor.
            await monitorStop.CancelAsync().ConfigureAwait(false);
            try
            {
                await monitorTask.WaitAsync(MonitorStopWait, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Warn("monitor did not stop in time");
            }

            _log.Info("stopped", ("reason", stop.IsCancellationRequested ? "signal" : "stdin_eof"));
        }

        return exit;
    }

    private Task<int> RunHttpAsync(CancellationToken stop)
    {
        _log.Error("http transport is not available yet");
        return Task.FromResult(2);
    }
}
