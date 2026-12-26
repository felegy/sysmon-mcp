using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace SysMon.Hooks;

/// <summary>
/// Who listens on a loopback TCP port, from <c>/proc/net/tcp</c> and <c>/proc/net/tcp6</c>. The service port is unprivileged, so
/// while the service is down any local user could listen there, collect tokens and write into the agents' context.
/// </summary>
public static class LoopbackPeer
{
    private const string Listen = "0A";

    /// <summary>
    /// Whether the hook may talk to a listener of this uid: root, a system user, a systemd dynamic user (61184..65519), the
    /// overflow uid 65534 (a uid not mapped into this user namespace) or the hook's own user.
    /// </summary>
    public static bool IsTrusted(uint uid, uint self) => uid < 1000 || uid == self || uid is >= 61184 and <= 65519 or 65534;

    /// <summary>The uid of the listener that serves <paramref name="endpoint"/>; null when none is visible.</summary>
    public static uint? ListenerUid(IPEndPoint endpoint, string? tcp, string? tcp6)
    {
        uint? wildcard = null;
        foreach (var table in (string?[])[tcp, tcp6])
        {
            foreach (var line in (table ?? "").Split('\n'))
            {
                // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid ...
                var f = line.Split(' ', 9, StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 8 || f[3] != Listen || !uint.TryParse(f[7], NumberStyles.None, CultureInfo.InvariantCulture, out var uid)
                    || Parse(f[1]) is not { } local || local.Port != endpoint.Port) continue;
                if (local.Address.Equals(endpoint.Address)) return uid; // the kernel prefers the exact address too
                // [::] usually serves IPv4 as well.
                if (local.Address.Equals(IPAddress.IPv6Any)
                    || (local.Address.Equals(IPAddress.Any) && endpoint.AddressFamily == AddressFamily.InterNetwork)) wildcard ??= uid;
            }
        }

        return wildcard;
    }

    /// <summary>Throws when an untrusted user listens on the endpoint. Without a visible listener (a NAT rule) it passes.</summary>
    public static void Require(IPEndPoint endpoint, uint self)
    {
        if (ListenerUid(endpoint, Read("/proc/net/tcp"), Read("/proc/net/tcp6")) is { } uid && !IsTrusted(uid, self))
            throw new HookException($"the service port belongs to uid {uid.ToString(CultureInfo.InvariantCulture)}, an ordinary user; not talking to it");
    }

    private static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // "0100007F:223D": 32-bit words in host byte order, then the port.
    private static IPEndPoint? Parse(string text)
    {
        var colon = text.IndexOf(':');
        if (colon is not (8 or 32) || !ushort.TryParse(text.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port)) return null;
        var bytes = new byte[colon / 2];
        for (var i = 0; i < colon; i += 8)
        {
            if (!uint.TryParse(text.AsSpan(i, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var word)) return null;
            BitConverter.TryWriteBytes(bytes.AsSpan(i / 2), word);
        }

        var ip = new IPAddress(bytes);
        return new IPEndPoint(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip, port);
    }
}
