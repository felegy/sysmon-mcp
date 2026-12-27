using System.ComponentModel;
using SysMon.Metrics;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Metrics;

/// <summary>Which ends of the journalctl child are reported (for the log); the followers' own tests cover the rest.</summary>
public class JournalChildLoopTests
{
    private static readonly DateTimeOffset T0 = new(2026, 7, 28, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    /// <summary>A child that runs for the given time and exits without a line.</summary>
    private sealed class ShortChild(ManualTimeProvider time, TimeSpan runs, bool noAccess = false) : IJournalProcess
    {
        public bool NoAccess => noAccess;
        public event Action? NoAccessDetected { add { } remove { } }

        public Task<string?> ReadLineAsync(CancellationToken ct)
        {
            time.Advance(runs);
            return Task.FromResult<string?>(null);
        }

        public void Kill() { }
        public void Dispose() { }
    }

    /// <summary>Runs the loop through all starts, without real waits, and returns what it reported and how long it wanted to wait.</summary>
    private static async Task<(List<string> Reported, List<int> Waits)> RunAsync(params Func<ManualTimeProvider, IJournalProcess?>[] starts)
    {
        var time = new ManualTimeProvider(T0);
        var reported = new List<string>();
        var waits = new List<int>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = 0;
        using var loop = new JournalChildLoop(() => starts[next++](time), time,
            (wait, ct) =>
            {
                waits.Add((int)wait.TotalSeconds);
                if (next < starts.Length) return Task.CompletedTask;
                done.TrySetResult();
                return Task.Delay(Timeout.Infinite, ct);
            },
            (reason, wait) => reported.Add($"{reason} ({(int)wait.TotalSeconds})"), () => { }, _ => null);
        loop.Start();
        await done.Task.WaitAsync(Wait, TestContext.Current.CancellationToken);
        await loop.StopAsync(Wait);
        return (reported, waits);
    }

    private static Func<ManualTimeProvider, IJournalProcess?> Throws(Func<Exception> error) => _ => throw error();

    private static Func<ManualTimeProvider, IJournalProcess?> Runs(int seconds, bool noAccess = false) =>
        time => new ShortChild(time, TimeSpan.FromSeconds(seconds), noAccess);

    [Fact]
    public async Task A_missing_journalctl_is_reported_once_and_retried_as_before()
    {
        var missing = Throws(() => new Win32Exception(2, "No such file or directory"));
        var (reported, waits) = await RunAsync([.. Enumerable.Repeat(missing, 20)]);

        Assert.Equal(["journalctl failed: No such file or directory (2)"], reported);
        Assert.Equal([2, 4, 8, 16, 32, .. Enumerable.Repeat(60, 15)], waits);
    }

    [Fact]
    public async Task A_changed_reason_is_reported()
    {
        var (reported, _) = await RunAsync(_ => null, _ => null, Runs(0), Runs(0), Runs(0, noAccess: true), Runs(0, noAccess: true), _ => null);

        Assert.Equal(
            ["journalctl could not be started (2)", "journalctl exited (8)", "no access to the system journal (32)", "journalctl could not be started (60)"],
            reported);
    }

    [Fact]
    public async Task Only_the_text_of_an_error_changing_is_not_a_new_reason_but_another_error_is()
    {
        var n = 0;
        var (reported, _) = await RunAsync(
            Throws(() => new IOException($"pid {++n}")), Throws(() => new IOException($"pid {++n}")),
            Throws(() => new Win32Exception(2, "missing")), Throws(() => new Win32Exception(13, "denied")));

        Assert.Equal(["journalctl failed: pid 1 (2)", "journalctl failed: missing (8)", "journalctl failed: denied (16)"], reported);
    }

    [Fact]
    public async Task The_same_reason_is_reported_again_after_a_healthy_run()
    {
        var (reported, waits) = await RunAsync(Runs(0), Runs(29), Runs(30), Runs(0));

        Assert.Equal(["journalctl exited (2)", "journalctl exited (2)"], reported); // the first and the healthy one
        Assert.Equal([2, 4, 2, 4], waits);
    }

    [Fact]
    public async Task Each_follower_reports_a_reason_of_its_own()
    {
        var reports = new List<string>();
        using var both = new CountdownEvent(2);
        Action<string, TimeSpan> Report(string who) => (reason, _) =>
        {
            lock (reports) reports.Add($"{who}: {reason}");
            both.Signal();
        };
        using var earlyoom = new EarlyOomJournalFollower(() => null, new ManualTimeProvider(T0), (_, ct) => Task.Delay(Timeout.Infinite, ct), Report("earlyoom"));
        using var kernel = new KernelOomFollower(() => null, new ManualTimeProvider(T0), (_, ct) => Task.Delay(Timeout.Infinite, ct), Report("kernel"));
        earlyoom.Start();
        kernel.Start();

        Assert.True(await Task.Run(() => both.Wait(Wait), TestContext.Current.CancellationToken));
        lock (reports)
            Assert.Equal(["earlyoom: journalctl could not be started", "kernel: journalctl could not be started"], reports.Order(StringComparer.Ordinal));
    }
}
