using SysMon.Events;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Push;
using SysMon.Transports;
using SysMon.Transports.Http;

namespace SysMon.Hosting;

/// <summary>Builds the whole service graph once from the configuration and runs it until it is told to stop.</summary>
public sealed class ServerHost : IDisposable
{
    private static readonly TimeSpan MonitorStopWait = TimeSpan.FromSeconds(2);

    private readonly SysMonConfig _config;
    private readonly Log _log;
    private readonly SystemdNotifier _notifier;
    private readonly EarlyOomJournalFollower _follower;
    private readonly EventStore _events;
    private readonly EventRecorder _recorder;
    private int _stopping;

    public HealthMonitor Monitor { get; }

    public HealthService Health { get; }

    public McpServer Server { get; }

    public SubscriberHub Hub { get; }

    public ServerHost(SysMonConfig config, Log log, string procRoot = "/", SystemdNotifier? notifier = null,
        Func<IJournalProcess?>? journalStarter = null)
    {
        _config = config;
        _log = log;
        _notifier = notifier ?? new SystemdNotifier(_ => null, log);

        var procFs = new ProcFs(procRoot);
        var reader = new MetricsReader(procFs, diskExclusion: config.DiskExclude);
        var sampler = new Sampler(reader, TimeProvider.System);
        var interval = TimeSpan.FromMilliseconds(config.IntervalMs);
        var peaks = new PeakRing(PeakRing.CapacityFor(interval, PeakRing.MaxWindow));

        var identifier = new KillIdentifier(reader, TimeProvider.System);
        _events = new EventStore(config.StateDir, TimeProvider.System, (msg, detail) => log.Warn(msg, ("detail", detail)));
        Monitor = new HealthMonitor(sampler.Take, config.Thresholds, peaks, TimeProvider.System,
            onError: ex => log.Warn("monitor error", ("error", ex.Message)),
            containers: new ContainerWatcher(reader, interval, peaks.Containers),
            killIdentifier: identifier);
        EventRecorder? recorder = null; // assigned below; the follower only calls back after Start()
        _follower = new EarlyOomJournalFollower(journalStarter ?? JournalctlProcess.Start, TimeProvider.System,
            onRestart: (reason, wait) => log.Warn("earlyoom journal follower restarting",
                ("reason", reason), ("retry_in_s", (long)wait.TotalSeconds)),
            onKill: kill =>
            {
                identifier.Record(kill);
                recorder?.OnKill(kill);
            });
        _recorder = recorder = new EventRecorder(_events, reader, () => Monitor.Current?.Sample, Monitor.Containers?.Tracker, identifier, TimeProvider.System);
        Health = new HealthService(sampler, config.Thresholds, Monitor, () => _follower.LastKillAt);
        var tools = ToolRegistry.Create(reader, new EarlyOomReader(new CommandRunner(), procFs, TimeProvider.System, _follower, identifier), Health, Monitor, TimeProvider.System, events: _events);
        Server = new McpServer(tools, Health, AppInfo.Version);
        Hub = new SubscriberHub(log);
        Monitor.Changed += Hub.OnChanged;
        Monitor.Changed += _recorder.OnStatusChange;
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
            ("token", _config.Token is null ? "unset" : "set"),
            ("events", _events.Persistent ? "persistent" : "memory"),
            ("state_dir", _config.StateDir));
        foreach (var warning in _config.Warnings) _log.Warn("configuration", ("detail", warning));

        _follower.Start();
        using var monitorStop = new CancellationTokenSource();
        var monitorTask = Monitor.RunAsync(TimeSpan.FromMilliseconds(_config.IntervalMs), monitorStop.Token);

        // Step 1 of the shutdown: every subscriber gets its graceful ending as soon as a stop is requested.
        using var onStop = stop.Register(() =>
        {
            NotifyStopping();
            Hub.CompleteAll(EndReason.Shutdown);
        });

        var exit = 0;
        McpHttpServer? http = null;
        try
        {
            // Step 2: the transport flushes the endings (it waits at most 2 s) and returns.
            if (_config.Mode == RunMode.Stdio)
            {
                using var transport = new StdioTransport(stdin, stdout, Server, Hub, _log);
                _notifier.Ready();
                await transport.RunAsync(stop).ConfigureAwait(false);
            }
            else
            {
                http = new McpHttpServer(_config.Listen!, _config.SocketMode, _config.Token, Server, Hub, Health, Monitor, _log);
                exit = await RunHttpAsync(http, stop).ConfigureAwait(false);
            }
        }
        finally
        {
            NotifyStopping();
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

            // Step 3b: kill the journalctl follower child.
            await _follower.StopAsync(MonitorStopWait).ConfigureAwait(false);

            // Step 4: close the listener and remove the Unix socket file.
            http?.Dispose();

            _log.Info("stopped", ("reason", exit != 0 ? "error" : stop.IsCancellationRequested || _config.Mode == RunMode.Http ? "signal" : "stdin_eof"));
        }

        return exit;
    }

    public void Dispose() => _follower.Dispose();

    /// <summary>STOPPING=1 goes out once, when the shutdown begins (signal, stdin EOF or a failed start).</summary>
    private void NotifyStopping()
    {
        if (Interlocked.Exchange(ref _stopping, 1) == 0) _notifier.Stopping();
    }

    private async Task<int> RunHttpAsync(McpHttpServer http, CancellationToken stop)
    {
        try
        {
            http.Start();
        }
        catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or InvalidOperationException
                                      or UnauthorizedAccessException)
        {
            _log.Error("cannot listen", ("listen", _config.Listen?.ToString()), ("error", e.Message));
            return 1;
        }

        _log.Info("listening", ("endpoint", http.LocalEndPoint?.ToString()));
        _notifier.Ready();
        await http.RunAsync(stop).ConfigureAwait(false);
        return 0;
    }
}
