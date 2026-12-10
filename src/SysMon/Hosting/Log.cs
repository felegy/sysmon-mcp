using System.Globalization;
using System.Text;
using SysMon.Protocol;

namespace SysMon.Hosting;

public enum LogLevel
{
    Debug = 0,
    Info = 1,
    Warn = 2,
    Error = 3,
}

/// <summary>
/// Thread-safe logfmt writer (stderr in production). One line per event:
/// <c>ts=... level=info msg="..." key=value</c>. The token and the Authorization header are never passed in here.
/// </summary>
public sealed class Log(TextWriter output, LogLevel minimum, Func<DateTimeOffset>? clock = null)
{
    private const int MaxValueLength = 200;

    private readonly Lock _lock = new();

    public LogLevel Minimum => minimum;

    public bool IsEnabled(LogLevel level) => level >= minimum;

    public void Debug(string msg, params (string Key, object? Value)[] fields) => Write(LogLevel.Debug, msg, fields);

    public void Info(string msg, params (string Key, object? Value)[] fields) => Write(LogLevel.Info, msg, fields);

    public void Warn(string msg, params (string Key, object? Value)[] fields) => Write(LogLevel.Warn, msg, fields);

    public void Error(string msg, params (string Key, object? Value)[] fields) => Write(LogLevel.Error, msg, fields);

    public void Write(LogLevel level, string msg, params (string Key, object? Value)[] fields)
    {
        if (level < minimum) return;

        var sb = new StringBuilder(160);
        sb.Append("ts=").Append((clock?.Invoke() ?? DateTimeOffset.UtcNow).UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
        sb.Append(" level=").Append(level switch
        {
            LogLevel.Debug => "debug",
            LogLevel.Info => "info",
            LogLevel.Warn => "warn",
            _ => "error",
        });
        sb.Append(" msg=");
        AppendValue(sb, msg);
        foreach (var (key, value) in fields)
        {
            if (value is null) continue;
            sb.Append(' ').Append(key).Append('=');
            AppendValue(sb, value is IFormattable f ? f.ToString(null, CultureInfo.InvariantCulture) : value.ToString() ?? "");
        }

        sb.Append('\n');
        var line = sb.ToString();
        lock (_lock)
        {
            try
            {
                output.Write(line);
                output.Flush();
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // A broken log sink must never take the server down.
            }
        }
    }

    /// <summary>The section 9 line: one per handled request.</summary>
    public void Request(
        string transport, string? httpMethod, string? path, string? protocolVersionHeader,
        RequestLog log, int? status, TimeSpan duration)
    {
        if (!IsEnabled(LogLevel.Info)) return;
        var client = log.ClientName is null ? null : log.ClientVersion is null ? log.ClientName : log.ClientName + "/" + log.ClientVersion;
        Write(LogLevel.Info, "request",
            ("transport", transport),
            ("http_method", httpMethod),
            ("path", path),
            ("mcp_protocol_version", protocolVersionHeader),
            ("rpc_method", log.Method),
            ("client", client),
            ("era", log.Era switch { Era.Modern => "modern", Era.Legacy => "legacy", _ => null }),
            ("version", log.Version),
            ("status", status?.ToString(CultureInfo.InvariantCulture) ?? "-"),
            ("error_code", log.ErrorCode),
            ("duration_ms", (long)duration.TotalMilliseconds));
    }

    public void SubscriptionOpened(string kind, int subscriber, string transport) =>
        Info("subscription opened", ("kind", kind), ("subscriber", subscriber), ("transport", transport));

    /// <summary>reason: client_closed | cancelled | overflow | shutdown.</summary>
    public void SubscriptionClosed(string kind, int subscriber, string reason) =>
        Info("subscription closed", ("kind", kind), ("subscriber", subscriber), ("reason", reason));

    /// <summary>One line per push written to a subscriber.</summary>
    public void Push(string kind, int subscriber, string status) =>
        Info("push", ("kind", kind), ("subscriber", subscriber), ("status", status));

    private static void AppendValue(StringBuilder sb, string value)
    {
        if (value.Length > MaxValueLength) value = value[..MaxValueLength] + "...";
        var needsQuote = value.Length == 0;
        foreach (var c in value)
        {
            if (c is ' ' or '"' or '\\' or '=' || char.IsControl(c)) { needsQuote = true; break; }
        }

        if (!needsQuote)
        {
            sb.Append(value);
            return;
        }

        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (char.IsControl(c)) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
    }
}
