using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using SysMon.Hosting;

namespace SysMon.Tests.Hosting;

public sealed class SystemdNotifierTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sysmon-notify-").FullName;
    private readonly StringWriter _logOutput = new();

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private Log DebugLog() => new(_logOutput, LogLevel.Debug);

    private static Socket Bind(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified) { ReceiveTimeout = 5000 };
        socket.Bind(new UnixDomainSocketEndPoint(path));
        return socket;
    }

    private static string Receive(Socket socket)
    {
        var buffer = new byte[256];
        var n = socket.Receive(buffer);
        return Encoding.UTF8.GetString(buffer, 0, n);
    }

    [Fact]
    public void Ready_and_stopping_arrive_on_a_filesystem_socket()
    {
        var path = Path.Combine(_dir, "notify");
        using var receiver = Bind(path);
        var notifier = new SystemdNotifier(n => n == "NOTIFY_SOCKET" ? path : null, DebugLog());

        Assert.True(notifier.Enabled);
        notifier.Ready();
        Assert.Equal("READY=1", Receive(receiver));
        notifier.Stopping();
        Assert.Equal("STOPPING=1", Receive(receiver));
    }

    [Fact]
    public void Abstract_names_start_with_an_at_sign()
    {
        var name = "sysmon-test-" + Guid.NewGuid().ToString("N");
        using var receiver = Bind("\0" + name);
        var notifier = new SystemdNotifier(_ => "@" + name, DebugLog());

        notifier.Ready();
        Assert.Equal("READY=1", Receive(receiver));
    }

    [Fact]
    public void Unset_or_empty_is_a_silent_no_op()
    {
        foreach (var value in new string?[] { null, "" })
        {
            var notifier = new SystemdNotifier(_ => value, DebugLog());
            Assert.False(notifier.Enabled);
            Assert.False(notifier.Send("READY=1"));
        }

        Assert.Equal("", _logOutput.ToString());
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("@")]
    [InlineData("vsock:1:2")]
    public void Unsupported_forms_are_ignored(string value)
    {
        var notifier = new SystemdNotifier(_ => value, DebugLog());
        Assert.False(notifier.Enabled);
        Assert.False(notifier.Send("READY=1"));
    }

    [Fact]
    public void A_bad_path_never_throws_and_logs_at_debug_level()
    {
        var path = Path.Combine(_dir, "nobody-listens");
        var notifier = new SystemdNotifier(_ => path, DebugLog());

        Assert.False(notifier.Send("READY=1"));
        Assert.Contains("level=debug msg=\"sd_notify failed\"", _logOutput.ToString());

        // A path that is far too long for sockaddr_un is also swallowed.
        Assert.False(new SystemdNotifier(_ => "/" + new string('x', 300), DebugLog()).Send("READY=1"));
    }

    [Fact]
    public void Failures_are_silent_above_debug_level()
    {
        var output = new StringWriter();
        var notifier = new SystemdNotifier(_ => Path.Combine(_dir, "nobody-listens"), new Log(output, LogLevel.Info));
        Assert.False(notifier.Send("READY=1"));
        Assert.Equal("", output.ToString());
    }

    [Fact]
    public async Task Stdio_host_sends_ready_then_stopping_once()
    {
        var path = Path.Combine(_dir, "notify");
        using var receiver = Bind(path);
        var log = new Log(TextWriter.Null, LogLevel.Error);
        var (config, errors) = SysMonConfig.Load([], _ => null);
        Assert.Empty(errors);

        using var host = new ServerHost(config!, log, notifier: new SystemdNotifier(_ => path, log),
            journalStarter: () => null);
        var pipe = new Pipe();
        using var stop = new CancellationTokenSource();
        var run = host.RunAsync(pipe.Reader.AsStream(), Stream.Null, stop.Token);

        Assert.Equal("READY=1", await Task.Run(() => Receive(receiver), TestContext.Current.CancellationToken));
        await stop.CancelAsync();
        Assert.Equal(0, await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("STOPPING=1", await Task.Run(() => Receive(receiver), TestContext.Current.CancellationToken));

        // Exactly one STOPPING datagram: nothing else is queued.
        receiver.ReceiveTimeout = 200;
        Assert.Throws<SocketException>(() => Receive(receiver));
    }
}
