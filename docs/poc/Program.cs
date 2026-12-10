// Minimal read-only system health MCP server (stdio), Native AOT friendly.
// No NuGet dependencies and no reflection-based JSON: only Utf8JsonWriter / JsonDocument.
// Two transports: stdio (default) or HTTP over TCP / Unix socket (env SYSMON_LISTEN) for a systemd system service.
// Everything comes from /proc, /sys, `systemctl is-active` and (optionally) the journal.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SysMon;

static class Program
{
    const long MiB = 1024 * 1024;
    const string NoArgs = """{"type":"object","properties":{}}""";
    const string TopArgs = """{"type":"object","properties":{"n":{"type":"integer","description":"How many processes (1-50, default 10)"}}}""";

    static readonly Tool[] Tools =
    [
        new("health", "One-call verdict: ok / warn / critical with reasons. Call this first.", NoArgs, (w, _) => Health(w)),
        new("memory", "RAM and swap usage in MiB (ram_available is the number that matters).", NoArgs, (w, _) => WriteMemory(w, MemInfo())),
        new("pressure", "PSI for cpu, memory, io (% of time stalled, avg10/avg60/avg300). memory.full avg10 > ~10 means thrashing.", NoArgs, (w, _) => Pressure(w)),
        new("zram", "zram device stats: stored vs compressed size, ratio, RAM actually used.", NoArgs, (w, _) => Zram(w)),
        new("load", "Load average and CPU count.", NoArgs, (w, _) => Load(w)),
        new("top_memory_processes", "Top-N processes by resident memory (RSS, MiB).", TopArgs, TopProcesses),
        new("earlyoom", "earlyoom state, kernel OOM-kill counter, and recent earlyoom journal lines (if readable).", NoArgs, (w, _) => EarlyOom(w)),
    ];

    static void Main(string[] args)
    {
        // `sysmon-mcp`                 -> stdio transport (agent spawns it)
        // `sysmon-mcp --http [addr]`   -> HTTP transport (systemd service); addr overrides $SYSMON_LISTEN
        // $SYSMON_LISTEN set           -> HTTP transport too
        //   tcp://127.0.0.1:8765 (default)  |  unix:///run/sysmon/sysmon.sock
        int i = Array.IndexOf(args, "--http");
        if (i >= 0 || Environment.GetEnvironmentVariable("SYSMON_LISTEN") is not null)
        {
            string? addr = i >= 0 && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;
            ServeHttp(addr);
            return;
        }

        var stdout = Console.OpenStandardOutput();
        string? line;
        while ((line = Console.In.ReadLine()) is not null)
        {
            if (line.Length == 0) continue;
            var reply = HandleMessage(line);
            if (reply is null) continue;
            stdout.Write(reply, 0, reply.Length);
            stdout.WriteByte((byte)'\n');
            stdout.Flush();
        }
    }

    // ---------- HTTP transport (MCP "streamable HTTP") over raw sockets: TCP or Unix domain socket ----------
    // Hand-rolled minimal HTTP/1.1 (Connection: close, Content-Length bodies only): AOT-safe, no dependencies.
    // Env: SYSMON_LISTEN (tcp://host:port | unix:///path/to.sock), SYSMON_SOCKET_MODE (octal, default 660),
    //      SYSMON_TOKEN (optional bearer token).

    static void ServeHttp(string? listenArg)
    {
        string listen = listenArg ?? Environment.GetEnvironmentVariable("SYSMON_LISTEN") ?? "tcp://127.0.0.1:8765";
        string? token = Environment.GetEnvironmentVariable("SYSMON_TOKEN");
        Socket server;
        string shown;

        if (listen.StartsWith("unix://", StringComparison.Ordinal) || listen.StartsWith('/'))
        {
            string path = listen.StartsWith("unix://", StringComparison.Ordinal) ? listen[7..] : listen;
            File.Delete(path); // stale socket from a previous run (no-op if absent)
            server = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            server.Bind(new UnixDomainSocketEndPoint(path));
            int mode = Convert.ToInt32(Environment.GetEnvironmentVariable("SYSMON_SOCKET_MODE") ?? "660", 8);
            File.SetUnixFileMode(path, (UnixFileMode)mode);
            shown = $"unix:{path}";
        }
        else
        {
            string hp = listen.StartsWith("tcp://", StringComparison.Ordinal) ? listen[6..] : listen;
            int colon = hp.LastIndexOf(':');
            if (colon < 0) throw new ArgumentException($"Bad SYSMON_LISTEN '{listen}', expected tcp://host:port or unix:///path");
            string host = hp[..colon].Trim('[', ']');
            var ip = IPAddress.TryParse(host, out var parsed) ? parsed : Dns.GetHostAddresses(host)[0];
            int port = int.Parse(hp[(colon + 1)..], CultureInfo.InvariantCulture);
            server = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            server.Bind(new IPEndPoint(ip, port));
            shown = $"tcp://{hp}";
        }

        server.Listen(64);
        new Thread(MonitorLoop) { IsBackground = true }.Start();
        Console.Error.WriteLine($"sysmon-mcp listening on {shown} (endpoint /mcp)");
        while (true)
        {
            var client = server.Accept();
            ThreadPool.QueueUserWorkItem(_ => Serve(client, token));
        }
    }

    sealed record Req(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

    static Req? ReadRequest(NetworkStream ns)
    {
        var buf = new byte[16384];
        int len = 0, headEnd = -1;
        while (headEnd < 0)
        {
            if (len == buf.Length) throw new InvalidDataException("header too large");
            int n = ns.Read(buf, len, buf.Length - len);
            if (n == 0) return null;
            len += n;
            headEnd = Encoding.ASCII.GetString(buf, 0, len).IndexOf("\r\n\r\n", StringComparison.Ordinal);
        }

        var lines = Encoding.ASCII.GetString(buf, 0, headEnd).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 3) throw new InvalidDataException("bad request line");
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in lines.Skip(1))
        {
            int c = l.IndexOf(':');
            if (c > 0) headers[l[..c].Trim().ToLowerInvariant()] = l[(c + 1)..].Trim();
        }

        int bodyStart = headEnd + 4;
        var body = Array.Empty<byte>();
        if (headers.ContainsKey("transfer-encoding")) throw new NotSupportedException("chunked request bodies unsupported");
        if (headers.TryGetValue("content-length", out var cl))
        {
            int clen = int.Parse(cl, CultureInfo.InvariantCulture);
            if (clen < 0 || clen > 1_000_000) throw new InvalidDataException("bad content-length");
            body = new byte[clen];
            int have = Math.Min(clen, len - bodyStart);
            Array.Copy(buf, bodyStart, body, 0, have);
            if (have < clen && headers.TryGetValue("expect", out var ex) && ex.Equals("100-continue", StringComparison.OrdinalIgnoreCase))
                ns.Write(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"));
            while (have < clen)
            {
                int n = ns.Read(body, have, clen - have);
                if (n == 0) throw new IOException("unexpected EOF");
                have += n;
            }
        }
        return new Req(first[0], first[1], headers, body);
    }

    static void Respond(NetworkStream ns, int code, string reason, string? contentType = null, byte[]? body = null, string extraHeaders = "")
    {
        var head = $"HTTP/1.1 {code} {reason}\r\n"
                 + (contentType is null ? "" : $"Content-Type: {contentType}\r\n")
                 + $"Content-Length: {body?.Length ?? 0}\r\nConnection: close\r\n{extraHeaders}\r\n";
        ns.Write(Encoding.ASCII.GetBytes(head));
        if (body is { Length: > 0 }) ns.Write(body);
        ns.Flush();
    }

    static bool TokenOk(string? token, Req req)
    {
        if (token is null) return true;
        if (!req.Headers.TryGetValue("authorization", out var got)) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(got), Encoding.UTF8.GetBytes($"Bearer {token}"));
    }

    static void Serve(Socket sock, string? token)
    {
        bool keepOpen = false;
        try
        {
            sock.ReceiveTimeout = 10_000;
            sock.SendTimeout = 10_000;
            using var ns = new NetworkStream(sock, ownsSocket: false);
            var req = ReadRequest(ns);
            if (req is null) return;

            if (req.Path.Split('?')[0] != "/mcp") { Respond(ns, 404, "Not Found"); return; }
            if (!TokenOk(token, req)) { Respond(ns, 401, "Unauthorized"); return; }
            // DNS-rebinding protection: browsers always send Origin, CLI agents don't.
            if (req.Headers.ContainsKey("origin")) { Respond(ns, 403, "Forbidden"); return; }

            if (req.Method == "GET")
            {
                // Server->client SSE stream (MCP 2025-03-26 .. 2025-11-25). Used to push health-change notifications.
                if (!(req.Headers.TryGetValue("accept", out var acc) && acc.Contains("text/event-stream", StringComparison.Ordinal)))
                { Respond(ns, 406, "Not Acceptable"); return; }
                ns.Write(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n: connected\n\n"));
                ns.Flush();
                sock.SendTimeout = 3000; // a stuck client must not stall the broadcaster
                lock (Streams) Streams.Add(sock);
                keepOpen = true; // the monitor thread owns the socket from here on
                return;
            }
            if (req.Method != "POST") { Respond(ns, 405, "Method Not Allowed", extraHeaders: "Allow: GET, POST\r\n"); return; }

            var reply = HandleMessage(Encoding.UTF8.GetString(req.Body));
            if (reply is null) Respond(ns, 202, "Accepted"); // notification
            else Respond(ns, 200, "OK", "application/json", reply);
        }
        catch (Exception e) when (e is IOException or SocketException or InvalidDataException or FormatException
                                     or NotSupportedException or ObjectDisposedException or OverflowException)
        {
            Console.Error.WriteLine($"request error: {e.Message}");
        }
        finally { if (!keepOpen) sock.Dispose(); }
    }

    // ---------- SSE push: notifications/message on health status change ----------

    static readonly List<Socket> Streams = new();
    static int eventId;

    static void Broadcast(string sse)
    {
        var bytes = Encoding.UTF8.GetBytes(sse);
        lock (Streams)
        {
            for (int i = Streams.Count - 1; i >= 0; i--)
            {
                try { Streams[i].Send(bytes); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException)
                {
                    Streams[i].Dispose();
                    Streams.RemoveAt(i);
                }
            }
        }
    }

    static int Rank(string level) => level switch { "critical" => 2, "warn" => 1, _ => 0 };

    static void MonitorLoop()
    {
        // Sampling is cheap (two small /proc reads), so 1 s by default. Tunable: SYSMON_INTERVAL_MS (200..60000).
        int intervalMs = int.TryParse(Environment.GetEnvironmentVariable("SYSMON_INTERVAL_MS"), out var iv)
            ? Math.Clamp(iv, 200, 60_000) : 1000;
        string last = "ok";
        int calm = 0;                       // consecutive samples that were better than `last`
        long lastWrite = Environment.TickCount64;
        while (true)
        {
            Thread.Sleep(intervalMs);
            try
            {
                var a = Assess();
                int cur = Rank(a.Level), prev = Rank(last);
                // Escalate immediately; de-escalate only after 5 calm samples (no flapping around a threshold).
                if (cur > prev || (cur < prev && ++calm >= 5))
                {
                    last = a.Level;
                    calm = 0;
                    Broadcast(Notification(a));
                    lastWrite = Environment.TickCount64;
                }
                else if (cur >= prev)
                {
                    calm = 0;
                }
                if (Environment.TickCount64 - lastWrite >= 15_000)
                {
                    Broadcast(": keepalive\n\n"); // also detects and drops dead clients
                    lastWrite = Environment.TickCount64;
                }
            }
            catch (Exception e) when (e is IOException or KeyNotFoundException or FormatException) { }
        }
    }

    static string Notification(Assessment a)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WriteString("method", "notifications/message");
            w.WritePropertyName("params");
            w.WriteStartObject();
            w.WriteString("level", a.Level switch { "critical" => "critical", "warn" => "warning", _ => "info" });
            w.WriteString("logger", "sysmon");
            w.WritePropertyName("data");
            w.WriteStartObject();
            w.WriteString("status", a.Level);
            w.WriteStartArray("reasons");
            foreach (var r in a.Reasons) w.WriteStringValue(r);
            w.WriteEndArray();
            w.WriteEndObject();
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return $"id: {Interlocked.Increment(ref eventId)}\ndata: {Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)}\n\n";
    }

    // ---------- JSON-RPC / MCP plumbing (transport independent) ----------

    static byte[]? HandleMessage(string json)
    {
        try { return Handle(json); }
        catch (JsonException) { return Error(default, -32700, "Parse error"); }
    }

    static byte[]? Handle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // Notifications (no id) and responses need no reply.
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var id)) return null;
        if (!root.TryGetProperty("method", out var m) || m.GetString() is not { } method) return null;
        root.TryGetProperty("params", out var p);

        switch (method)
        {
            case "initialize":
            {
                string? ver = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("protocolVersion", out var v) ? v.GetString() : null;
                return Reply(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteString("protocolVersion", ver ?? "2025-06-18");
                    w.WritePropertyName("capabilities");
                    w.WriteStartObject();
                    w.WritePropertyName("tools");
                    w.WriteStartObject();
                    w.WriteEndObject();
                    w.WritePropertyName("logging");
                    w.WriteStartObject();
                    w.WriteEndObject();
                    w.WriteEndObject();
                    w.WritePropertyName("serverInfo");
                    w.WriteStartObject();
                    w.WriteString("name", "sysmon");
                    w.WriteString("version", "1.4.0");
                    w.WriteEndObject();
                    w.WriteEndObject();
                });
            }
            case "ping":
            case "logging/setLevel": // accepted, ignored: we only push state changes
                return Reply(id, w => { w.WriteStartObject(); w.WriteEndObject(); });

            case "tools/list":
                return Reply(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteStartArray("tools");
                    foreach (var t in Tools)
                    {
                        w.WriteStartObject();
                        w.WriteString("name", t.Name);
                        w.WriteString("description", t.Description);
                        w.WritePropertyName("inputSchema");
                        w.WriteRawValue(t.Schema);
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                });

            case "tools/call":
            {
                string? name = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("name", out var n) ? n.GetString() : null;
                var tool = Array.Find(Tools, t => t.Name == name);
                if (tool is null) return Error(id, -32602, $"Unknown tool: {name}");

                JsonElement args = p.TryGetProperty("arguments", out var a) ? a : default;
                string text;
                bool isError = false;
                try
                {
                    using var ms = new MemoryStream();
                    using (var tw = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
                        tool.Run(tw, args);
                    text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                }
                catch (Exception e) { text = e.Message; isError = true; }

                return Reply(id, w =>
                {
                    w.WriteStartObject();
                    w.WriteStartArray("content");
                    w.WriteStartObject();
                    w.WriteString("type", "text");
                    w.WriteString("text", text);
                    w.WriteEndObject();
                    w.WriteEndArray();
                    w.WriteBoolean("isError", isError);
                    w.WriteEndObject();
                });
            }
            default:
                return Error(id, -32601, $"Method not found: {method}");
        }
    }

    static byte[] Reply(JsonElement id, Action<Utf8JsonWriter> result) =>
        Send(id, w => { w.WritePropertyName("result"); result(w); });

    static byte[] Error(JsonElement id, int code, string message) =>
        Send(id, w =>
        {
            w.WritePropertyName("error");
            w.WriteStartObject();
            w.WriteNumber("code", code);
            w.WriteString("message", message);
            w.WriteEndObject();
        });

    static byte[] Send(JsonElement id, Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (id.ValueKind == JsonValueKind.Undefined) w.WriteNullValue(); else id.WriteTo(w);
            body(w);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    // ---------- /proc and /sys readers ----------

    static Dictionary<string, long> MemInfo()
    {
        var d = new Dictionary<string, long>();
        foreach (var l in File.ReadLines("/proc/meminfo"))
        {
            int i = l.IndexOf(':');
            if (i < 0) continue;
            var parts = l[(i + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var kb))
                d[l[..i]] = kb * 1024;
        }
        return d;
    }

    static Dictionary<string, Dictionary<string, double>> ReadPsi(string name)
    {
        var res = new Dictionary<string, Dictionary<string, double>>();
        try
        {
            foreach (var l in File.ReadLines($"/proc/pressure/{name}"))
            {
                var parts = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                var kv = new Dictionary<string, double>();
                foreach (var pair in parts.Skip(1))
                {
                    var x = pair.Split('=');
                    if (x.Length == 2 && double.TryParse(x[1], CultureInfo.InvariantCulture, out var val)) kv[x[0]] = val;
                }
                res[parts[0]] = kv;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return res;
    }

    static double PsiValue(string res, string kind, string key = "avg10") =>
        ReadPsi(res).TryGetValue(kind, out var kv) && kv.TryGetValue(key, out var v) ? v : 0.0;

    static double Round1(double v) => Math.Round(v, 1);

    // ---------- tools ----------

    static void WriteMemory(Utf8JsonWriter w, Dictionary<string, long> m)
    {
        long total = m["MemTotal"], avail = m["MemAvailable"], swapTotal = m["SwapTotal"], swapFree = m["SwapFree"];
        w.WriteStartObject();
        w.WriteNumber("ram_total_mib", total / MiB);
        w.WriteNumber("ram_available_mib", avail / MiB);
        w.WriteNumber("ram_available_pct", Round1(100.0 * avail / total));
        w.WriteNumber("swap_total_mib", swapTotal / MiB);
        w.WriteNumber("swap_free_mib", swapFree / MiB);
        if (swapTotal > 0) w.WriteNumber("swap_free_pct", Round1(100.0 * swapFree / swapTotal));
        else w.WriteNull("swap_free_pct");
        w.WriteEndObject();
    }

    static void WritePsi(Utf8JsonWriter w, string resource)
    {
        w.WriteStartObject();
        foreach (var (kind, kv) in ReadPsi(resource))
        {
            w.WritePropertyName(kind);
            w.WriteStartObject();
            foreach (var (k, v) in kv) w.WriteNumber(k, v);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    static void Pressure(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        foreach (var r in new[] { "cpu", "memory", "io" })
        {
            w.WritePropertyName(r);
            WritePsi(w, r);
        }
        w.WriteEndObject();
    }

    static void Zram(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        foreach (var dir in Directory.GetDirectories("/sys/block", "zram*").Order())
        {
            try
            {
                var mm = File.ReadAllText($"{dir}/mm_stat").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                long orig = long.Parse(mm[0], CultureInfo.InvariantCulture);
                long compr = long.Parse(mm[1], CultureInfo.InvariantCulture);
                long used = long.Parse(mm[2], CultureInfo.InvariantCulture);
                long disk = long.Parse(File.ReadAllText($"{dir}/disksize").Trim(), CultureInfo.InvariantCulture);
                w.WritePropertyName(Path.GetFileName(dir));
                w.WriteStartObject();
                w.WriteNumber("disksize_mib", disk / MiB);
                w.WriteNumber("stored_data_mib", orig / MiB);
                w.WriteNumber("compressed_mib", compr / MiB);
                w.WriteNumber("ram_used_mib", used / MiB);
                if (compr > 0) w.WriteNumber("ratio", Math.Round((double)orig / compr, 2));
                else w.WriteNull("ratio");
                w.WriteEndObject();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or IndexOutOfRangeException) { }
        }
        w.WriteEndObject();
    }

    static void Load(Utf8JsonWriter w)
    {
        var p = File.ReadAllText("/proc/loadavg").Split(' ');
        w.WriteStartObject();
        w.WriteNumber("load1", double.Parse(p[0], CultureInfo.InvariantCulture));
        w.WriteNumber("load5", double.Parse(p[1], CultureInfo.InvariantCulture));
        w.WriteNumber("load15", double.Parse(p[2], CultureInfo.InvariantCulture));
        w.WriteNumber("cpus", Environment.ProcessorCount);
        w.WriteEndObject();
    }

    static void TopProcesses(Utf8JsonWriter w, JsonElement args)
    {
        int n = 10;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("n", out var nv) && nv.TryGetInt32(out var parsed))
            n = Math.Clamp(parsed, 1, 50);

        var procs = new List<(int Pid, string Name, long RssMiB)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out int pid)) continue;
            try
            {
                string name = "?";
                long rssKb = 0;
                foreach (var l in File.ReadLines($"{dir}/status"))
                {
                    if (l.StartsWith("Name:", StringComparison.Ordinal)) name = l[5..].Trim();
                    else if (l.StartsWith("VmRSS:", StringComparison.Ordinal))
                    {
                        var parts = l.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 1) long.TryParse(parts[1], CultureInfo.InvariantCulture, out rssKb);
                    }
                }
                if (rssKb > 0) procs.Add((pid, name, rssKb / 1024));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }

        w.WriteStartArray();
        foreach (var (pid, name, rss) in procs.OrderByDescending(x => x.RssMiB).Take(n))
        {
            w.WriteStartObject();
            w.WriteNumber("pid", pid);
            w.WriteString("name", name);
            w.WriteNumber("rss_mib", rss);
            w.WriteEndObject();
        }
        w.WriteEndArray();
    }

    static string Run(string file, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000)) { proc.Kill(true); return "error: timeout"; }
            var o = stdout.Result.Trim();
            return o.Length > 0 ? o : stderr.Result.Trim();
        }
        catch (Exception e) { return "error: " + e.Message; }
    }

    static void EarlyOom(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("active", Run("systemctl", "is-active", "earlyoom"));
        long oomKills = -1;
        try
        {
            foreach (var l in File.ReadLines("/proc/vmstat"))
                if (l.StartsWith("oom_kill ", StringComparison.Ordinal))
                    oomKills = long.Parse(l.AsSpan(9), CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is IOException or FormatException) { }
        w.WriteNumber("kernel_oom_kill_total", oomKills);
        w.WriteString("recent_log", Run("journalctl", "-u", "earlyoom", "-n", "10", "--no-pager", "-o", "cat"));
        w.WriteEndObject();
    }

    static Assessment Assess()
    {
        var m = MemInfo();
        long total = m["MemTotal"], avail = m["MemAvailable"], swapTotal = m["SwapTotal"], swapFree = m["SwapFree"];
        double availPct = 100.0 * avail / total;
        double? swapPct = swapTotal > 0 ? 100.0 * swapFree / swapTotal : null;
        double some10 = PsiValue("memory", "some");
        double full10 = PsiValue("memory", "full");

        var reasons = new List<string>();
        string level = "ok";
        void Bump(string lvl, string why)
        {
            reasons.Add(why);
            if (lvl == "critical" || level == "ok") level = lvl;
        }

        string F(double v) => Round1(v).ToString("0.0", CultureInfo.InvariantCulture);
        if (availPct < 10) Bump("critical", $"RAM available {F(availPct)}%");
        else if (availPct < 20) Bump("warn", $"RAM available {F(availPct)}%");
        if (swapPct is < 15) Bump("warn", $"swap free {F(swapPct.Value)}%");
        if (full10 > 10) Bump("critical", $"memory PSI full avg10={F(full10)}");
        else if (some10 > 20) Bump("warn", $"memory PSI some avg10={F(some10)}");
        if (level != "ok")
            reasons.Add("consider: reduce parallel containers/jobs; earlyoom kills the biggest process at ~5% free RAM");
        return new Assessment(level, reasons, m);
    }

    static void Health(Utf8JsonWriter w)
    {
        var a = Assess();
        w.WriteStartObject();
        w.WriteString("status", a.Level);
        w.WriteStartArray("reasons");
        foreach (var r in a.Reasons) w.WriteStringValue(r);
        w.WriteEndArray();
        w.WritePropertyName("memory");
        WriteMemory(w, a.Mem);
        w.WritePropertyName("psi_memory");
        WritePsi(w, "memory");
        w.WriteEndObject();
    }
}

sealed record Tool(string Name, string Description, string Schema, Action<Utf8JsonWriter, JsonElement> Run);
sealed record Assessment(string Level, List<string> Reasons, Dictionary<string, long> Mem);
