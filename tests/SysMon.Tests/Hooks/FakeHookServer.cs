using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SysMon.Tests.Hooks;

/// <summary>A scripted loopback HTTP server: answers every request with <c>Respond(toolName, authorizationHeader)</c>.</summary>
internal sealed class FakeHookServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string?, Task<string>> _respond;
    public List<string?> Authorizations { get; } = [];

    /// <summary>The <c>Mcp-Name</c> of every request, in arrival order.</summary>
    public List<string> Tools { get; } = [];

    public FakeHookServer(Func<string, string?, string> respond)
        : this((tool, auth) => Task.FromResult(respond(tool, auth)))
    {
    }

    /// <summary>Async variant: a slow reply awaits instead of blocking a thread-pool thread (which can starve the client under load).</summary>
    public FakeHookServer(Func<string, string?, Task<string>> respond)
    {
        _respond = respond;
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Listen => "tcp://127.0.0.1:" + Port;

    public static string Http(int status, string body) =>
        $"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    public static string Ok(string structured) => Http(200, "{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"isError\":false,\"structuredContent\":" + structured + "}}");

    private async Task AcceptLoop()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket s;
            try
            {
                s = await _listener.AcceptSocketAsync(_stop.Token);
            }
            catch
            {
                return;
            }

            _ = Task.Run(() => Handle(s));
        }
    }

    private async Task Handle(Socket s)
    {
        using (s)
        {
            try
            {
                var sb = new StringBuilder();
                var buf = new byte[4096];
                while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var n = await s.ReceiveAsync(buf, _stop.Token);
                    if (n == 0) return;
                    sb.Append(Encoding.UTF8.GetString(buf, 0, n));
                }

                var head = sb.ToString();
                string? Header(string name) => head.Split("\r\n").Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                    .Select(l => l[(name.Length + 1)..].Trim()).FirstOrDefault();
                lock (Authorizations) Authorizations.Add(Header("Authorization"));
                lock (Tools) Tools.Add(Header("Mcp-Name") ?? "");
                var reply = await _respond(Header("Mcp-Name") ?? "", Header("Authorization"));
                await s.SendAsync(Encoding.UTF8.GetBytes(reply), _stop.Token);
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
