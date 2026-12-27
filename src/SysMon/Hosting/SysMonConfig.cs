using System.Globalization;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol.Tools;
using SysMon.Transports.Http;

namespace SysMon.Hosting;

public enum RunMode
{
    Stdio,
    Http,
}

/// <summary>Validated runtime configuration (spec section 4).</summary>
public sealed record SysMonConfig(
    RunMode Mode,
    ListenAddress? Listen,
    int SocketMode,
    string? Token,
    int IntervalMs,
    LogLevel LogLevel,
    Thresholds Thresholds,
    MountPatterns DiskExclude,
    IReadOnlyList<string> Warnings,
    string? StateDir = null,
    IReadOnlyList<WatchedCgroup>? Watched = null,
    IReadOnlyList<string>? AllowedHosts = null,
    IReadOnlyList<string>? Tools = null,
    MountPatterns? DiskCritical = null)
{
    /// <summary>The cgroups to watch (SYSMON_WATCH_CGROUPS); empty if none.</summary>
    public IReadOnlyList<WatchedCgroup> Watched { get; init; } = Watched ?? [];

    /// <summary>Extra Host header values to serve (SYSMON_ALLOWED_HOSTS); empty if none.</summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = AllowedHosts ?? [];

    public const string DefaultListen = "tcp://127.0.0.1:8765";

    /// <summary>Read through the injected getenv and nothing else: the environment is never enumerated.</summary>
    internal static readonly string[] EnvNames =
        ["SYSMON_LISTEN", "SYSMON_SOCKET_MODE", "SYSMON_TOKEN", "SYSMON_ALLOWED_HOSTS", "SYSMON_INTERVAL_MS", "SYSMON_LOG_LEVEL", "SYSMON_THRESHOLDS", "SYSMON_DISK_EXCLUDE", "SYSMON_DISK_CRITICAL", "SYSMON_WATCH_CGROUPS", "SYSMON_TOOLS", "STATE_DIRECTORY", "SYSMON_STATE_DIR"];

    public static (SysMonConfig? Config, IReadOnlyList<string> Errors) Load(string[] args, Func<string, string?> getenv)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        string? Env(string name)
        {
            var value = getenv(name);
            return string.IsNullOrEmpty(value) ? null : value;
        }

        // ---- arguments ----
        var http = false;
        string? argAddress = null;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--http")
            {
                http = true;
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) argAddress = args[++i];
            }
            else
            {
                errors.Add($"unknown argument '{args[i]}'");
            }
        }

        var envListen = Env("SYSMON_LISTEN");
        var mode = http || envListen is not null ? RunMode.Http : RunMode.Stdio;

        ListenAddress? listen = null;
        if (mode == RunMode.Http)
        {
            listen = ListenAddress.Parse(argAddress ?? envListen ?? DefaultListen, out var listenError);
            if (listen is null) errors.Add(listenError!);
        }

        // ---- socket mode ----
        var socketMode = Convert.ToInt32("660", 8);
        if (Env("SYSMON_SOCKET_MODE") is { } modeText)
        {
            if (!TryParseOctalMode(modeText, out socketMode))
            {
                errors.Add($"SYSMON_SOCKET_MODE '{modeText}' is not an octal mode between 0 and 0777");
                socketMode = Convert.ToInt32("660", 8);
            }
        }

        // ---- allowed Host header values ----
        var (allowedHosts, hostErrors) = HostAllowList.Parse(Env("SYSMON_ALLOWED_HOSTS"));
        errors.AddRange(hostErrors);

        // ---- advertised tools: a typo would silently hide a tool, so it is an error ----
        IReadOnlyList<string>? tools = null;
        if (Env("SYSMON_TOOLS") is { } toolsText)
        {
            var names = toolsText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var name in names)
                if (!ToolRegistry.Names.Contains(name)) errors.Add($"SYSMON_TOOLS '{name}' is not a tool; the tools are: {string.Join(", ", ToolRegistry.Names)}");
            if (names.Length > 0) tools = names;
        }

        // ---- interval ----
        var interval = 1000;
        if (Env("SYSMON_INTERVAL_MS") is { } intervalText)
        {
            if (long.TryParse(intervalText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms))
                interval = (int)Math.Clamp(ms, 200, 60_000);
            else
                errors.Add($"SYSMON_INTERVAL_MS '{intervalText}' is not a number");
        }

        // ---- log level ----
        var level = LogLevel.Info;
        if (Env("SYSMON_LOG_LEVEL") is { } levelText)
        {
            switch (levelText.Trim().ToLowerInvariant())
            {
                case "debug": level = LogLevel.Debug; break;
                case "info": level = LogLevel.Info; break;
                case "warn": level = LogLevel.Warn; break;
                case "error": level = LogLevel.Error; break;
                default: errors.Add($"SYSMON_LOG_LEVEL '{levelText}' must be debug, info, warn or error"); break;
            }
        }

        // ---- thresholds: problems are warnings, the defaults stay ----
        var (thresholds, thresholdErrors) = Thresholds.Parse(Env("SYSMON_THRESHOLDS"));
        warnings.AddRange(thresholdErrors);

        // ---- disk lists: unlike the other variables an empty value counts (no mount) ----
        var (diskExclude, diskErrors) = MountPatterns.Parse("SYSMON_DISK_EXCLUDE", getenv("SYSMON_DISK_EXCLUDE"), MountPatterns.Excluded);
        errors.AddRange(diskErrors);
        var (diskCritical, criticalErrors) = MountPatterns.Parse("SYSMON_DISK_CRITICAL", getenv("SYSMON_DISK_CRITICAL"), MountPatterns.Critical);
        errors.AddRange(criticalErrors);

        // ---- watched cgroups: bad items are warnings, the rest still works ----
        var (watched, watchWarnings) = WatchedCgroup.ParseList(Env("SYSMON_WATCH_CGROUPS"));
        warnings.AddRange(watchWarnings);

        // ---- state directory: systemd's STATE_DIRECTORY (first entry) wins over SYSMON_STATE_DIR; neither means memory only ----
        string? stateDir = null;
        if (Env("SYSMON_STATE_DIR") is { } stateText)
        {
            if (Path.IsPathRooted(stateText)) stateDir = stateText;
            else errors.Add($"SYSMON_STATE_DIR '{stateText}' is not an absolute path");
        }

        if (Env("STATE_DIRECTORY") is { } systemdState)
        {
            var first = systemdState.Split(':')[0];
            if (Path.IsPathRooted(first)) stateDir = first;
            else warnings.Add($"STATE_DIRECTORY '{systemdState}' is not an absolute path and is ignored");
        }

        // The token is never echoed in errors or warnings.
        var token = Env("SYSMON_TOKEN");

        if (errors.Count > 0) return (null, errors);
        return (new SysMonConfig(mode, listen, socketMode, token, interval, level, thresholds, diskExclude, warnings, stateDir, watched, allowedHosts, tools, diskCritical), errors);
    }

    private static bool TryParseOctalMode(string text, out int mode)
    {
        mode = 0;
        text = text.Trim();
        if (text.Length is 0 or > 4) return false;
        var value = 0;
        foreach (var c in text)
        {
            if (c is < '0' or > '7') return false;
            value = value * 8 + (c - '0');
        }

        if (value > Convert.ToInt32("777", 8)) return false;
        mode = value;
        return true;
    }
}
