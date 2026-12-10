using SysMon.Hosting;
using SysMon.Protocol;

namespace SysMon.Tests.Hosting;

public class LogTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 30, 15, 123, TimeSpan.Zero);

    private static (Log Log, StringWriter Out) Make(LogLevel level = LogLevel.Debug)
    {
        var w = new StringWriter();
        return (new Log(w, level, () => Now), w);
    }

    [Fact]
    public void Line_format()
    {
        var (log, o) = Make();
        log.Info("hello world", ("a", 1), ("b", "x"));
        Assert.Equal("ts=2026-12-10T08:30:15.123Z level=info msg=\"hello world\" a=1 b=x\n", o.ToString());
    }

    [Fact]
    public void Plain_msg_is_not_quoted_and_null_fields_are_skipped()
    {
        var (log, o) = Make();
        log.Warn("push", ("k", null), ("z", 2));
        Assert.Equal("ts=2026-12-10T08:30:15.123Z level=warn msg=push z=2\n", o.ToString());
    }

    [Fact]
    public void Escapes_quotes_backslashes_and_newlines_in_one_line()
    {
        var (log, o) = Make();
        log.Info("m", ("v", "a\"b\\c\nd\re=f"));
        var text = o.ToString();
        Assert.Contains("v=\"a\\\"b\\\\c\\nd\\re=f\"", text);
        Assert.Single(text.TrimEnd('\n').Split('\n'));
    }

    [Fact]
    public void Level_filter()
    {
        var (log, o) = Make(LogLevel.Warn);
        log.Debug("d");
        log.Info("i");
        log.Warn("w");
        log.Error("e");
        var lines = o.ToString().TrimEnd('\n').Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Contains("level=warn", lines[0]);
        Assert.Contains("level=error", lines[1]);
    }

    [Fact]
    public void Request_line_has_the_section_9_fields()
    {
        var (log, o) = Make();
        var rl = new RequestLog(Era.Modern, "2026-07-28", "tools/call", "claude-code", "2.1", null);
        log.Request("tcp", "POST", "/mcp", "2026-07-28", rl, 200, TimeSpan.FromMilliseconds(12.7));
        var t = o.ToString();
        foreach (var part in new[]
                 {
                     "msg=request", "transport=tcp", "http_method=POST", "path=/mcp", "mcp_protocol_version=2026-07-28",
                     "rpc_method=tools/call", "client=claude-code/2.1", "era=modern", "version=2026-07-28", "status=200",
                     "duration_ms=12",
                 })
            Assert.Contains(part, t);
        Assert.DoesNotContain("error_code", t);
    }

    [Fact]
    public void Request_on_stdio_has_dash_status_and_error_code()
    {
        var (log, o) = Make();
        log.Request("stdio", null, null, null, RequestLog.Empty with { ErrorCode = -32601 }, null, TimeSpan.Zero);
        var t = o.ToString();
        Assert.Contains("transport=stdio", t);
        Assert.Contains("status=-", t);
        Assert.Contains("error_code=-32601", t);
        Assert.DoesNotContain("http_method", t);
    }

    [Fact]
    public void Hostile_client_values_cannot_forge_lines_and_are_truncated()
    {
        var (log, o) = Make();
        var rl = RequestLog.Empty with { Method = "x\nts=evil level=error", ClientName = new string('n', 500) };
        log.Request("tcp", "POST", "/mcp", null, rl, 200, TimeSpan.Zero);
        var text = o.ToString();
        Assert.Single(text.TrimEnd('\n').Split('\n'));
        Assert.True(text.Length < 600);
    }

    [Fact]
    public void Subscription_and_push_lines()
    {
        var (log, o) = Make();
        log.SubscriptionOpened("modern_listen", 3, "tcp");
        log.Push("resources_updated", 3, "critical");
        log.SubscriptionClosed("modern_listen", 3, "client_closed");
        var lines = o.ToString().TrimEnd('\n').Split('\n');
        Assert.Contains("msg=\"subscription opened\" kind=modern_listen subscriber=3 transport=tcp", lines[0]);
        Assert.Contains("msg=push kind=resources_updated subscriber=3 status=critical", lines[1]);
        Assert.Contains("msg=\"subscription closed\" kind=modern_listen subscriber=3 reason=client_closed", lines[2]);
    }

    [Fact]
    public void Token_never_appears_because_nothing_logs_headers()
    {
        // Request() has no parameter that can carry headers; a request that held a token only reports its fields.
        var (log, o) = Make();
        const string token = "SUPER-SECRET-TOKEN";
        var headers = new Dictionary<string, string> { ["authorization"] = "Bearer " + token };
        log.Request("tcp", "POST", "/mcp", headers.GetValueOrDefault("mcp-protocol-version"), RequestLog.Empty, 401, TimeSpan.Zero);
        Assert.DoesNotContain(token, o.ToString());
        Assert.DoesNotContain("Bearer", o.ToString());
    }

    [Fact]
    public void Broken_sink_does_not_throw()
    {
        var log = new Log(new ThrowingWriter(), LogLevel.Info);
        log.Info("x");
    }

    private sealed class ThrowingWriter : StringWriter
    {
        public override void Write(string? value) => throw new IOException("boom");
    }
}
