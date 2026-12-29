using System.Text;
using SysMon.Hosting;

namespace SysMon.Tests.Hosting;

public sealed class ServerHostTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("sysmon-host-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<(int? Exit, Exception? Error, string Log, string Events)> RunAsync(Stream stdin, params string[] args)
    {
        var output = new StringWriter();
        var (config, errors) = SysMonConfig.Load(args, n => n == "SYSMON_STATE_DIR" ? _dir : null);
        Assert.Empty(errors);
        using var host = new ServerHost(config!, new Log(output, LogLevel.Info), journalStarter: () => null, kernelJournalStarter: () => null);
        int? exit = null;
        var error = await Record.ExceptionAsync(async () =>
            exit = await host.RunAsync(stdin, Stream.Null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
        var file = Path.Combine(_dir, "events.jsonl");
        return (exit, error, output.ToString(), File.Exists(file) ? await File.ReadAllTextAsync(file) : "");
    }

    [Fact]
    public async Task An_unexpected_error_is_logged_and_records_no_service_stop()
    {
        var (_, error, log, events) = await RunAsync(new FailingStream());

        Assert.IsType<InvalidOperationException>(error); // still ends the process, so systemd starts it again
        Assert.Contains("level=error msg=\"unexpected error, stopping\" type=InvalidOperationException error=boom", log);
        Assert.Contains("msg=stopped reason=error", log);
        Assert.DoesNotContain("\"stop\"", events);
    }

    [Fact]
    public async Task The_end_of_stdin_is_a_graceful_stop()
    {
        var (exit, error, log, events) = await RunAsync(new MemoryStream());

        Assert.Null(error);
        Assert.Equal(0, exit);
        Assert.Contains("msg=stopped reason=stdin_eof", log);
        Assert.Contains("\"stop\"", events);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("memory", 0)]
    [InlineData("io", 0)]
    [InlineData("cpu", 0)]
    public async Task A_kernel_without_pressure_data_is_logged_once(string? file, int lines)
    {
        Directory.CreateDirectory(Path.Combine(_dir, "proc", "pressure"));
        if (file is not null)
            await File.WriteAllTextAsync(Path.Combine(_dir, "proc", "pressure", file), "some avg10=0.00 avg60=0.00 avg300=0.00 total=0\n",
                TestContext.Current.CancellationToken);
        var output = new StringWriter();
        using var host = new ServerHost(SysMonConfig.Load([], _ => null).Config!, new Log(output, LogLevel.Info), _dir, journalStarter: () => null);
        for (var i = 0; i < 3; i++) host.Monitor.Tick();

        Assert.Equal(lines, output.ToString().Split('\n')
            .Count(l => l.EndsWith("level=warn msg=\"no pressure data\" detail=\"" + SysMon.Monitor.HealthAssessor.NoPressureNote + "\" try=\"kernel parameter psi=1\"", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_failed_start_records_no_service_stop()
    {
        var path = Path.Combine(_dir, "taken");
        await File.WriteAllTextAsync(path, "not a socket", Encoding.UTF8, TestContext.Current.CancellationToken);
        var (exit, error, log, events) = await RunAsync(Stream.Null, "--http", "unix://" + path);

        Assert.Null(error);
        Assert.Equal(1, exit);
        Assert.Contains("msg=stopped reason=error", log);
        Assert.DoesNotContain("\"stop\"", events);
    }

    /// <summary>Fails in a way the transport does not expect.</summary>
    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new InvalidOperationException("boom"));
    }
}
