using System.Net.Sockets;
using System.Text;

namespace SysMon.Hosting;

/// <summary>
/// Minimal sd_notify(3): one datagram per call to the socket named by NOTIFY_SOCKET. This is the only variable
/// besides the SYSMON_ ones that the server reads, and it goes through the same injectable getenv. Unset means no-op.
/// Sending never throws; a failure is logged at debug level.
/// </summary>
public sealed class SystemdNotifier(Func<string, string?> getenv, Log log)
{
    public const string EnvName = "NOTIFY_SOCKET";

    public bool Enabled => ResolvePath() is not null;

    public void Ready() => Send("READY=1");

    public void Stopping() => Send("STOPPING=1");

    /// <summary>Sends one datagram; returns true if it was handed to the socket.</summary>
    public bool Send(string message)
    {
        var path = ResolvePath();
        if (path is null) return false;

        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified)
            {
                SendTimeout = 1000,
            };
            socket.Connect(new UnixDomainSocketEndPoint(path));
            socket.Send(Encoding.UTF8.GetBytes(message));
            return true;
        }
        catch (Exception e) when (e is SocketException or IOException or ObjectDisposedException or ArgumentException
                                      or PlatformNotSupportedException)
        {
            log.Debug("sd_notify failed", ("message", message), ("error", e.Message));
            return false;
        }
    }

    /// <summary>'/path' is a filesystem socket, '@name' the abstract namespace ('\0name'); anything else is ignored.</summary>
    private string? ResolvePath()
    {
        var value = getenv(EnvName);
        if (string.IsNullOrEmpty(value)) return null;
        if (value[0] == '/') return value;
        if (value[0] == '@' && value.Length > 1) return "\0" + value[1..];
        log.Debug("sd_notify ignored", ("reason", "NOTIFY_SOCKET is neither a path nor an abstract name"));
        return null;
    }
}
