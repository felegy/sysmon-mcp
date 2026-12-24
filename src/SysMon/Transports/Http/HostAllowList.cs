using System.Net;
using System.Net.Sockets;
using SysMon.Hosting;

namespace SysMon.Transports.Http;

/// <summary>
/// Which <c>Host</c> header values are served (DNS-rebinding protection: a page on evil.example whose name is re-pointed at
/// 127.0.0.1 still sends <c>Host: evil.example</c>). On TCP: localhost, 127.0.0.1, [::1], the bound address unless it is a
/// wildcard, and the configured hosts. A Unix socket is not reachable from a browser, so it is only checked when hosts are
/// configured (a TCP bridge in front of it). The port is ignored: a published or bridged port may differ.
/// </summary>
public sealed class HostAllowList
{
    // Null: every request passes.
    private readonly HashSet<string>? _hosts;

    public HostAllowList(ListenAddress address, IReadOnlyList<string>? configured = null)
    {
        if (address is not ListenAddress.Tcp && configured is not { Count: > 0 }) return;
        _hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "::1" };
        if (address is ListenAddress.Tcp { Address: var ip } && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any))
            _hosts.Add(ip.ToString());
        foreach (var host in configured ?? []) _hosts.Add(host);
    }

    /// <summary>Whether a request with this <c>Host</c> value (null: no header) is served.</summary>
    public bool Allows(string? header) => _hosts is null || (HostOf(header) is { } host && _hosts.Contains(host));

    /// <summary>
    /// Parses a comma-separated list of host names and IP literals (IPv6 with or without brackets), without ports. Empty
    /// items are skipped; anything else, also a wildcard, is an error. Never throws.
    /// </summary>
    public static (IReadOnlyList<string> Hosts, IReadOnlyList<string> Errors) Parse(string? spec)
    {
        var hosts = new List<string>();
        var errors = new List<string>();
        foreach (var raw in (spec ?? "").Split(','))
        {
            var item = raw.Trim();
            if (item.Length == 0) continue;
            if (IPv6(item.StartsWith('[') && item.EndsWith(']') ? item[1..^1] : item) is { } v6) hosts.Add(v6);
            else if (IsName(item)) hosts.Add(item);
            else errors.Add($"SYSMON_ALLOWED_HOSTS entry '{item}' is not a host name or IP address (no port, no wildcard)");
        }

        return (hosts, errors);
    }

    // The host of "host", "host:port", "[v6]" or "[v6]:port"; null for anything else.
    private static string? HostOf(string? header)
    {
        if (string.IsNullOrEmpty(header)) return null;
        string host, rest;
        if (header[0] == '[')
        {
            var close = header.IndexOf(']');
            if (close < 0 || IPv6(header[1..close]) is not { } v6) return null;
            (host, rest) = (v6, header[(close + 1)..]);
        }
        else
        {
            var colon = header.IndexOf(':');
            (host, rest) = colon < 0 ? (header, "") : (header[..colon], header[colon..]);
            if (!IsName(host)) return null;
        }

        return rest.Length == 0 || (rest[0] == ':' && rest.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0) ? host : null;
    }

    private static bool IsName(string text) =>
        text.Length > 0 && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    /// <summary>The canonical form of an IPv6 literal, else null.</summary>
    private static string? IPv6(string text) =>
        text.Contains(':') && !text.Contains('[') && !text.Contains('%') && IPAddress.TryParse(text, out var ip)
        && ip.AddressFamily == AddressFamily.InterNetworkV6 ? ip.ToString() : null;
}
