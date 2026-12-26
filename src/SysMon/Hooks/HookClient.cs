using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SysMon.Hosting;
using SysMon.Metrics;

namespace SysMon.Hooks;

public sealed class HookException(string message) : Exception(message);

/// <summary>
/// A minimal HTTP/1.1 client for the local service: one POST per connection over a TCP or Unix socket, Connection:
/// close, no HttpClient. The timeout covers connect, send and receive together. The token is only ever put into the
/// Authorization header; it appears in no message.
/// </summary>
public sealed class HookClient(ListenAddress address, string? token, TimeSpan timeout)
{
    public const string ProtocolVersion = "2026-07-28";
    private const int MaxResponseBytes = 256 * 1024;
    private const int MaxHeaderBytes = 16 * 1024;

    public async Task<HookHealth> GetHealthAsync(CancellationToken ct)
    {
        using var doc = await CallToolAsync("health", ct).ConfigureAwait(false);
        var s = doc.RootElement;
        if (!s.TryGetProperty("status", out var st) || st.ValueKind != JsonValueKind.String) throw new HookException("health reply has no status");
        var reasons = new List<string>();
        if (s.TryGetProperty("reasons", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var r in arr.EnumerateArray())
                if (r.ValueKind == JsonValueKind.String && r.GetString() is { } text) reasons.Add(text);
        var lastKill = s.TryGetProperty("last_kill_at", out var lk) && lk.ValueKind == JsonValueKind.String ? lk.GetString() : null;
        return new HookHealth(st.GetString()!, reasons, string.IsNullOrEmpty(lastKill) ? null : lastKill);
    }

    public async Task<IReadOnlyList<EarlyOomKill>> GetKillsAsync(CancellationToken ct)
    {
        using var doc = await CallToolAsync("earlyoom", ct).ConfigureAwait(false);
        return ParseKills(doc.RootElement);
    }

    /// <summary>
    /// Reads <c>kills</c>. A kill that cannot be identified carries JSON nulls (or lacks fields); those become null or
    /// the default. One entry that still fails to parse is skipped and the others are kept.
    /// </summary>
    internal static List<EarlyOomKill> ParseKills(JsonElement root)
    {
        var kills = new List<EarlyOomKill>();
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("kills", out var arr) || arr.ValueKind != JsonValueKind.Array) return kills;
        foreach (var k in arr.EnumerateArray())
        {
            if (k.ValueKind != JsonValueKind.Object) continue;
            try
            {
                var at = Str(k, "at");
                var signal = Str(k, "signal") ?? "";
                var pid = Int(k, "pid") ?? 0;
                var name = Str(k, "name") ?? "";
                var rss = Long(k, "rss_mib");
                int? uid = Int(k, "uid");
                var identity = new KillIdentity(uid, Str(k, "user"), Int(k, "ppid"), Str(k, "parent"), Str(k, "cgroup"),
                    Str(k, "unit"), Str(k, "container_id"), Str(k, "identified_by"));
                // Servers before the kernel kills have no killer field: those are all earlyoom kills.
                var killer = Str(k, "killer") == EarlyOomKill.KernelKiller ? EarlyOomKill.KernelKiller : EarlyOomKill.EarlyOomKiller;
                kills.Add(new EarlyOomKill(at, signal, pid, name, rss, uid, identity, killer, Str(k, "constraint"), Str(k, "memcg"),
                    Long(k, "memory_max_mib"), Int(k, "oom_score_adj")));
            }
            catch (Exception e) when (e is InvalidOperationException or FormatException or ArgumentException)
            {
                // Skip this entry only.
            }
        }

        return kills;
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } t ? t : null;

    private static int? Int(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static long? Long(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i : null;

    /// <summary>A modern tools/call; returns <c>result.structuredContent</c> (the caller disposes the document).</summary>
    private async Task<JsonDocument> CallToolAsync(string tool, CancellationToken ct)
    {
        var body = BuildBody(tool);
        var (status, payload) = await PostAsync(body, tool, ct).ConfigureAwait(false);
        if (status != 200) throw new HookException($"service answered HTTP {status.ToString(CultureInfo.InvariantCulture)}");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            throw new HookException("service reply is not JSON");
        }

        try
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var result)
                && result.ValueKind == JsonValueKind.Object
                && !(result.TryGetProperty("isError", out var err) && err.ValueKind == JsonValueKind.True)
                && result.TryGetProperty("structuredContent", out var sc) && sc.ValueKind == JsonValueKind.Object)
            {
                // Hand out an independent document so the outer one can go.
                var copy = JsonDocument.Parse(sc.GetRawText());
                doc.Dispose();
                return copy;
            }
        }
        catch
        {
            doc.Dispose();
            throw;
        }

        doc.Dispose();
        throw new HookException("service reply has no structuredContent");
    }

    internal static byte[] BuildBody(string tool)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteNumber("id", 1);
            w.WriteString("method", "tools/call");
            w.WriteStartObject("params");
            w.WriteString("name", tool);
            w.WriteStartObject("arguments");
            w.WriteEndObject();
            w.WriteStartObject("_meta");
            w.WriteString("io.modelcontextprotocol/protocolVersion", ProtocolVersion);
            w.WriteStartObject("io.modelcontextprotocol/clientCapabilities");
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }

        return ms.ToArray();
    }

    private async Task<(int Status, byte[] Body)> PostAsync(byte[] body, string tool, CancellationToken outer)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        cts.CancelAfter(timeout);
        var ct = cts.Token;
        try
        {
            using var socket = address is ListenAddress.Unix
                ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
                : new Socket(((ListenAddress.Tcp)address).Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            EndPoint endpoint = address switch
            {
                ListenAddress.Unix u => new UnixDomainSocketEndPoint(u.Path),
                ListenAddress.Tcp t => new IPEndPoint(ConnectAddress(t.Address), t.Port),
                _ => throw new HookException("unsupported listen address"),
            };
            // Before and after: a listener that appears in between, or that closes once it has the connection, is seen by one.
            var loopback = endpoint is IPEndPoint { Address: var ip } && IPAddress.IsLoopback(ip) ? (IPEndPoint)endpoint : null;
            if (loopback is not null) LoopbackPeer.Require(loopback, UnixOwner.CurrentUid());
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            if (loopback is not null) LoopbackPeer.Require(loopback, UnixOwner.CurrentUid());

            var head = new StringBuilder()
                .Append("POST /mcp HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\nContent-Type: application/json\r\n")
                .Append("Accept: application/json\r\nMCP-Protocol-Version: ").Append(ProtocolVersion)
                .Append("\r\nMcp-Method: tools/call\r\nMcp-Name: ").Append(tool).Append("\r\n");
            if (!string.IsNullOrEmpty(token)) head.Append("Authorization: Bearer ").Append(token).Append("\r\n");
            head.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n\r\n");

            await SendAllAsync(socket, Encoding.ASCII.GetBytes(head.ToString()), ct).ConfigureAwait(false);
            await SendAllAsync(socket, body, ct).ConfigureAwait(false);
            return await ReadResponseAsync(socket, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new HookException("timed out");
        }
        catch (SocketException e)
        {
            throw new HookException("cannot reach the service (" + e.SocketErrorCode + ")");
        }
    }

    /// <summary>A service that listens on every address is reached over loopback.</summary>
    internal static IPAddress ConnectAddress(IPAddress listen) =>
        listen.Equals(IPAddress.Any) ? IPAddress.Loopback : listen.Equals(IPAddress.IPv6Any) ? IPAddress.IPv6Loopback : listen;

    private static async Task SendAllAsync(Socket socket, byte[] data, CancellationToken ct)
    {
        var sent = 0;
        while (sent < data.Length) sent += await socket.SendAsync(data.AsMemory(sent), SocketFlags.None, ct).ConfigureAwait(false);
    }

    private static async Task<(int Status, byte[] Body)> ReadResponseAsync(Socket socket, CancellationToken ct)
    {
        var buf = new byte[MaxResponseBytes + MaxHeaderBytes];
        var len = 0;
        var headerEnd = -1;
        var contentLength = -1;
        var status = 0;
        while (true)
        {
            if (headerEnd < 0)
            {
                var idx = buf.AsSpan(0, len).IndexOf("\r\n\r\n"u8);
                if (idx >= 0)
                {
                    headerEnd = idx + 4;
                    (status, contentLength) = ParseHead(Encoding.ASCII.GetString(buf, 0, idx));
                    if (contentLength > MaxResponseBytes) throw new HookException("response too large");
                }
                else if (len > MaxHeaderBytes)
                {
                    throw new HookException("response header too large");
                }
            }

            if (headerEnd >= 0 && contentLength >= 0 && len - headerEnd >= contentLength) break;
            if (len >= buf.Length) throw new HookException("response too large");

            var n = await socket.ReceiveAsync(buf.AsMemory(len, Math.Min(buf.Length - len, 16 * 1024)), SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) break;
            len += n;
        }

        if (headerEnd < 0) throw new HookException("incomplete response");
        var available = len - headerEnd;
        if (contentLength >= 0 && available < contentLength) throw new HookException("truncated response");
        var bodyLen = contentLength >= 0 ? contentLength : available;
        if (bodyLen > MaxResponseBytes) throw new HookException("response too large");
        return (status, buf.AsSpan(headerEnd, bodyLen).ToArray());
    }

    private static (int Status, int ContentLength) ParseHead(string head)
    {
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ', 3);
        if (parts.Length < 2 || !lines[0].StartsWith("HTTP/1.", StringComparison.Ordinal)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
            throw new HookException("bad status line");

        var contentLength = -1;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out contentLength)) throw new HookException("bad Content-Length");
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                throw new HookException("chunked responses are not supported");
            }
        }

        return (status, contentLength);
    }
}
