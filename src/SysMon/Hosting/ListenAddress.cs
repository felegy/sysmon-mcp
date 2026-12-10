using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SysMon.Hosting;

/// <summary>Where the HTTP transport listens: a TCP endpoint or a Unix domain socket path.</summary>
public abstract record ListenAddress
{
    /// <summary>Longest sun_path we accept (108 bytes on Linux including the terminating NUL).</summary>
    public const int MaxUnixPathBytes = 107;

    public sealed record Tcp(IPAddress Address, int Port) : ListenAddress
    {
        public override string ToString() => Address.AddressFamily == AddressFamily.InterNetworkV6
            ? $"tcp://[{Address}]:{Port.ToString(CultureInfo.InvariantCulture)}"
            : $"tcp://{Address}:{Port.ToString(CultureInfo.InvariantCulture)}";
    }

    public sealed record Unix(string Path) : ListenAddress
    {
        public override string ToString() => "unix://" + Path;
    }

    /// <summary>
    /// Parses <c>tcp://127.0.0.1:8765</c>, <c>tcp://[::1]:8765</c>, <c>tcp://localhost:8765</c>,
    /// <c>unix:///abs/path</c> or a bare absolute path. Only IP literals and "localhost" are accepted as hosts:
    /// there is no DNS resolution. Returns null and sets <paramref name="error"/> on failure.
    /// </summary>
    public static ListenAddress? Parse(string? text, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "listen address is empty";
            return null;
        }

        text = text.Trim();
        if (text.StartsWith("tcp://", StringComparison.Ordinal)) return ParseTcp(text["tcp://".Length..], out error);
        if (text.StartsWith("unix://", StringComparison.Ordinal)) return ParseUnix(text["unix://".Length..], out error);
        if (text.StartsWith('/')) return ParseUnix(text, out error);

        error = $"listen address '{text}': expected tcp://HOST:PORT, unix:///PATH or an absolute path";
        return null;
    }

    private static Unix? ParseUnix(string path, out string? error)
    {
        error = null;
        if (!path.StartsWith('/'))
        {
            error = $"unix socket path '{path}' must be absolute";
            return null;
        }

        if (path.Contains('\0'))
        {
            error = "unix socket path contains a NUL character";
            return null;
        }

        if (Encoding.UTF8.GetByteCount(path) > MaxUnixPathBytes)
        {
            error = $"unix socket path is longer than {MaxUnixPathBytes} bytes";
            return null;
        }

        return new Unix(path);
    }

    private static Tcp? ParseTcp(string hostPort, out string? error)
    {
        error = null;
        string host, portText;
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']');
            if (close < 0 || close + 1 >= hostPort.Length || hostPort[close + 1] != ':')
            {
                error = $"tcp address '{hostPort}': expected [IPV6]:PORT";
                return null;
            }

            host = hostPort[1..close];
            portText = hostPort[(close + 2)..];
        }
        else
        {
            var colon = hostPort.LastIndexOf(':');
            if (colon < 0)
            {
                error = $"tcp address '{hostPort}': missing :PORT";
                return null;
            }

            host = hostPort[..colon];
            portText = hostPort[(colon + 1)..];
        }

        if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            error = $"tcp port '{portText}' must be 1..65535";
            return null;
        }

        if (host == "localhost") return new Tcp(IPAddress.Loopback, port);

        // IPAddress.TryParse accepts shorthand such as "1" (= 0.0.0.1); require a real literal.
        var isV6 = hostPort.StartsWith('[');
        var literalShape = isV6 ? host.Contains(':') : host.Split('.').Length == 4;
        if (!literalShape || host.Contains('%') || !IPAddress.TryParse(host, out var ip)
            || ip.AddressFamily != (isV6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork))
        {
            error = $"tcp host '{host}' must be an IP literal or localhost (no DNS)";
            return null;
        }

        return new Tcp(ip, port);
    }
}
