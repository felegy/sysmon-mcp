using System.Text;
using System.Text.Json;
using SysMon.Hosting;
using SysMon.Monitor;
using SysMon.Push;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Push;

public class SubscriberHubTests
{
    private static SubscriberHub Hub(out StringWriter logOut, int max = 32, int cap = 16)
    {
        logOut = new StringWriter();
        return new SubscriberHub(new Log(logOut, LogLevel.Debug), max, cap);
    }

    private static HealthChange Change(HealthStatus from, HealthStatus to, double pct = 5, string[]? heldAdvice = null)
    {
        var sample = SampleBuilder.Make(availablePct: pct);
        var raw = HealthAssessor.Assess(sample, Thresholds.Default);
        return new HealthChange(from, to,
            new HealthSnapshot(sample, raw, to, SampleBuilder.T0) { HeldAdvice = heldAdvice ?? [] });
    }

    private static PushMessage Read(Subscriber s)
    {
        Assert.True(s.Reader.TryRead(out var item));
        return Assert.IsType<PushMessage>(item);
    }

    private static JsonDocument Doc(PushMessage m) => JsonDocument.Parse(m.Json);

    [Fact]
    public void Fan_out_builds_the_right_message_for_each_kind()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.ModernListen, Encoding.UTF8.GetBytes("\"abc\""), out var modern));
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStdio, null, out var stdio));

        hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Critical));

        var m = Read(modern);
        Assert.Equal("resources_updated", m.Kind);
        Assert.Equal("critical", m.Status);
        using (var d = Doc(m))
        {
            Assert.Equal("notifications/resources/updated", d.RootElement.GetProperty("method").GetString());
            Assert.Equal("sysmon://health", d.RootElement.GetProperty("params").GetProperty("uri").GetString());
            Assert.Equal("abc", d.RootElement.GetProperty("params").GetProperty("_meta")
                .GetProperty("io.modelcontextprotocol/subscriptionId").GetString());
        }

        foreach (var s in new[] { stream, stdio })
        {
            var l = Read(s);
            Assert.Equal("legacy_message", l.Kind);
            using var d = Doc(l);
            Assert.Equal("notifications/message", d.RootElement.GetProperty("method").GetString());
            var p = d.RootElement.GetProperty("params");
            Assert.Equal("critical", p.GetProperty("level").GetString());
            Assert.Equal("critical", p.GetProperty("data").GetProperty("status").GetString());
            Assert.NotEmpty(p.GetProperty("data").GetProperty("reasons").EnumerateArray());
        }
    }

    private static List<string?> LegacyReasons(SubscriberHub hub, Subscriber stream, HealthChange change)
    {
        hub.OnChanged(change);
        using var d = Doc(Read(stream));
        return [.. d.RootElement.GetProperty("params").GetProperty("data").GetProperty("reasons")
            .EnumerateArray().Select(r => r.GetString())];
    }

    [Fact]
    public void Legacy_push_while_recovering_says_why_the_status_is_held()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));

        // De-escalation critical -> warn held by hysteresis while the fresh sample is already ok (90% RAM free);
        // the monitor remembers that memory raised it.
        var reasons = LegacyReasons(hub, stream,
            Change(HealthStatus.Critical, HealthStatus.Warn, pct: 90, heldAdvice: [HealthAssessor.Advice]));
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.Advice], reasons);
    }

    [Fact]
    public void Legacy_push_holding_an_io_warn_carries_the_io_advice_not_the_memory_advice()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));
        var reasons = LegacyReasons(hub, stream,
            Change(HealthStatus.Warn, HealthStatus.Warn, pct: 90, heldAdvice: [HealthAssessor.IoAdvice]));
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.IoAdvice], reasons);
    }

    [Fact]
    public void Legacy_push_holding_a_disk_warn_carries_the_disk_advice()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));
        var reasons = LegacyReasons(hub, stream,
            Change(HealthStatus.Warn, HealthStatus.Warn, pct: 90, heldAdvice: [HealthAssessor.DiskAdvice]));
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.DiskAdvice], reasons);
    }

    [Fact]
    public void Legacy_push_holding_an_unknown_cause_falls_back_to_the_memory_advice()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));
        var reasons = LegacyReasons(hub, stream, Change(HealthStatus.Critical, HealthStatus.Warn, pct: 90));
        Assert.Equal(["recovering: status held at warn until 5 calmer samples", HealthAssessor.Advice], reasons);
    }

    [Fact]
    public void Legacy_push_back_to_ok_has_no_reasons()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));

        hub.OnChanged(Change(HealthStatus.Warn, HealthStatus.Ok, pct: 90));

        using var d = Doc(Read(stream));
        Assert.Empty(d.RootElement.GetProperty("params").GetProperty("data").GetProperty("reasons").EnumerateArray());
    }

    [Fact]
    public void Legacy_push_has_the_advice_line_exactly_once()
    {
        var hub = Hub(out _);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var stream));

        hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Critical, pct: 5));

        using var d = Doc(Read(stream));
        var reasons = d.RootElement.GetProperty("params").GetProperty("data").GetProperty("reasons")
            .EnumerateArray().Select(r => r.GetString()).ToList();
        Assert.Single(reasons, r => r == HealthAssessor.Advice);
        Assert.Equal(HealthAssessor.Advice, reasons[^1]);
    }

    [Fact]
    public void Numeric_listen_id_is_echoed_exactly()
    {
        var hub = Hub(out _);
        hub.TryAdd(SubscriptionKind.ModernListen, Encoding.UTF8.GetBytes("7"), out var s);
        hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Warn, 15));
        using var d = Doc(Read(s));
        Assert.Equal(7, d.RootElement.GetProperty("params").GetProperty("_meta")
            .GetProperty("io.modelcontextprotocol/subscriptionId").GetInt32());
    }

    [Fact]
    public void Overflow_drops_only_the_slow_subscriber()
    {
        var hub = Hub(out var log, cap: 2);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out var slow);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out var fast);

        for (var i = 0; i < 2; i++)
        {
            hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Warn));
            Read(fast);
        }

        Assert.Equal(2, hub.Count);
        hub.OnChanged(Change(HealthStatus.Warn, HealthStatus.Critical)); // slow's queue (2) is full now

        Assert.Equal(1, hub.Count);
        Assert.Equal(EndReason.Overflow, slow.EndedBecause);
        Assert.Null(fast.EndedBecause);
        Read(fast);
        Assert.Contains("reason=overflow", log.ToString());

        // The slow subscriber still drains what it had, then its channel is complete.
        Read(slow);
        Read(slow);
        Assert.True(slow.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void Max_subscribers_is_enforced_and_freed_by_remove()
    {
        var hub = Hub(out _, max: 2);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out var a));
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
        Assert.False(hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
        hub.Remove(a, EndReason.ClientClosed);
        Assert.True(hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
    }

    [Fact]
    public void Modern_listen_requires_a_raw_id()
    {
        var hub = Hub(out _);
        Assert.Throws<ArgumentNullException>(() => hub.TryAdd(SubscriptionKind.ModernListen, null, out _));
    }

    [Fact]
    public void Remove_is_idempotent_and_keeps_the_first_reason()
    {
        var hub = Hub(out var log);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out var s);
        hub.Remove(s, EndReason.Cancelled);
        hub.Remove(s, EndReason.ClientClosed);
        Assert.Equal(EndReason.Cancelled, s.EndedBecause);
        Assert.Equal(1, log.ToString().Split("subscription closed").Length - 1);
        Assert.True(s.Reader.TryRead(out var item));
        Assert.Equal(EndReason.Cancelled, Assert.IsType<PushEnd>(item).Reason);
        Assert.True(s.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void CompleteAll_ends_everyone_and_refuses_new_subscribers()
    {
        var hub = Hub(out _);
        hub.TryAdd(SubscriptionKind.ModernListen, Encoding.UTF8.GetBytes("1"), out var a);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out var b);

        hub.CompleteAll(EndReason.Shutdown);

        foreach (var s in new[] { a, b })
        {
            Assert.Equal(EndReason.Shutdown, s.EndedBecause);
            Assert.True(s.Reader.TryRead(out var item));
            Assert.Equal(EndReason.Shutdown, Assert.IsType<PushEnd>(item).Reason);
            Assert.True(s.Reader.Completion.IsCompleted);
        }

        Assert.Equal(0, hub.Count);
        Assert.False(hub.TryAdd(SubscriptionKind.LegacyStream, null, out _));
    }

    [Fact]
    public void FindListen_matches_raw_bytes_of_modern_listens_only()
    {
        var hub = Hub(out _);
        hub.TryAdd(SubscriptionKind.ModernListen, Encoding.UTF8.GetBytes("\"1\""), out var str);
        hub.TryAdd(SubscriptionKind.ModernListen, Encoding.UTF8.GetBytes("1"), out var num);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out _);

        Assert.Same(str, hub.FindListen(Encoding.UTF8.GetBytes("\"1\"")));
        Assert.Same(num, hub.FindListen(Encoding.UTF8.GetBytes("1")));
        Assert.Null(hub.FindListen(Encoding.UTF8.GetBytes("2")));
    }

    [Fact]
    public async Task OnChanged_never_blocks_with_a_full_queue()
    {
        var hub = Hub(out _, cap: 1);
        hub.TryAdd(SubscriptionKind.LegacyStream, null, out _);
        await Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++) hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Warn));
        }, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, hub.Count);
    }

    [Fact]
    public async Task Concurrent_add_remove_and_change_is_safe()
    {
        var hub = Hub(out _, max: 1000, cap: 4);
        var ct = TestContext.Current.CancellationToken;
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                if (hub.TryAdd(SubscriptionKind.LegacyStream, null, out var s))
                {
                    hub.OnChanged(Change(HealthStatus.Ok, HealthStatus.Warn));
                    hub.Remove(s, EndReason.ClientClosed);
                }
            }
        }, ct)).ToArray();
        await Task.WhenAll(tasks);
        Assert.Equal(0, hub.Count);
    }
}
