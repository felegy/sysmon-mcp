using System.Diagnostics;
using SysMon.Hosting;
using SysMon.Protocol;
using SysMon.Push;

namespace SysMon.Transports;

/// <summary>
/// Newline-delimited JSON-RPC over stdin/stdout. Requests are handled one after another; push notifications are
/// written by one pump per subscription through the shared <see cref="StdoutWriter"/>. Nothing else ever writes to
/// stdout.
/// </summary>
public sealed class StdioTransport(Stream stdin, Stream stdout, McpServer server, SubscriberHub hub, Log log) : IDisposable
{
    public const int MaxLineBytes = 1 << 20;
    private static readonly TimeSpan FlushWait = TimeSpan.FromSeconds(2);

    private readonly StdoutWriter _out = new(stdout);
    private readonly LegacySession _session = new();
    private readonly List<Task> _pumps = [];

    /// <summary>
    /// Reads until EOF or until <paramref name="stop"/> is cancelled, then ends every subscription (so active
    /// listens get their completion message) and waits briefly for the pumps to flush.
    /// </summary>
    public async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await ReadLoopAsync(stop).WaitAsync(stop).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            log.Warn("stdin read failed", ("error", e.Message));
        }
        finally
        {
            hub.CompleteAll(EndReason.Shutdown);
            Task[] pumps;
            lock (_pumps) pumps = [.. _pumps];
            try
            {
                await Task.WhenAll(pumps).WaitAsync(FlushWait, CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                log.Warn("stdout pumps did not finish in time");
            }
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[8192];
        var line = new List<byte>();
        var discarding = false;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = await stdin.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
            {
                if (!discarding && line.Count > 0) await HandleLineAsync([.. line], ct).ConfigureAwait(false);
                return;
            }

            var start = 0;
            while (start < n)
            {
                var nl = Array.IndexOf(buffer, (byte)'\n', start, n - start);
                var end = nl < 0 ? n : nl;

                if (!discarding)
                {
                    if (line.Count + (end - start) > MaxLineBytes)
                    {
                        discarding = true;
                        line.Clear();
                        log.Warn("stdin line too long", ("limit_bytes", MaxLineBytes));
                        await _out.WriteAsync(Messages.Error(null, McpErrors.InvalidRequest, "Request line too long"), ct)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        for (var i = start; i < end; i++) line.Add(buffer[i]);
                    }
                }

                if (nl < 0) break;

                if (discarding) discarding = false;
                else
                {
                    await HandleLineAsync([.. line], ct).ConfigureAwait(false);
                }

                line.Clear();
                start = nl + 1;
            }
        }
    }

    private async Task HandleLineAsync(byte[] line, CancellationToken ct)
    {
        var len = line.Length;
        while (len > 0 && line[len - 1] is (byte)'\r' or (byte)' ' or (byte)'\t') len--;
        var begin = 0;
        while (begin < len && line[begin] is (byte)' ' or (byte)'\t') begin++;
        if (begin == len) return; // empty line

        var versionBefore = _session.NegotiatedVersion;
        var started = Stopwatch.GetTimestamp();
        var outcome = server.Handle(line.AsMemory(begin, len - begin),
            new McpRequestContext(TransportKind.Stdio, Session: _session));

        switch (outcome)
        {
            case Reply reply:
                await _out.WriteAsync(reply.Body, ct).ConfigureAwait(false);
                break;
            case StartListen listen:
                await StartListenAsync(listen, ct).ConfigureAwait(false);
                break;
            case CancelListen cancel:
                if (hub.FindListen(cancel.RawId) is { } target) hub.Remove(target, EndReason.Cancelled);
                break;
        }

        log.Request("stdio", null, null, null, outcome.Log, null, Stopwatch.GetElapsedTime(started));

        if (versionBefore is null && _session.NegotiatedVersion is not null && outcome is Reply)
            StartLegacyPush();
    }

    private async Task StartListenAsync(StartListen listen, CancellationToken ct)
    {
        if (!hub.TryAdd(SubscriptionKind.ModernListen, listen.RawId, out var subscriber))
        {
            await _out.WriteAsync(Messages.Error(listen.RawId, McpErrors.InternalError, "too many subscriptions"), ct)
                .ConfigureAwait(false);
            return;
        }

        log.SubscriptionOpened(subscriber.Kind.Wire(), subscriber.Id, "stdio");
        await _out.WriteAsync(listen.AckMessage, ct).ConfigureAwait(false);
        TrackPump(subscriber);
    }

    private void StartLegacyPush()
    {
        if (!hub.TryAdd(SubscriptionKind.LegacyStdio, null, out var subscriber))
        {
            log.Warn("legacy push not started: too many subscribers");
            return;
        }

        log.SubscriptionOpened(subscriber.Kind.Wire(), subscriber.Id, "stdio");
        TrackPump(subscriber);
    }

    private void TrackPump(Subscriber subscriber)
    {
        var pump = PumpAsync(subscriber);
        lock (_pumps)
        {
            _pumps.RemoveAll(t => t.IsCompleted);
            _pumps.Add(pump);
        }
    }

    private async Task PumpAsync(Subscriber s)
    {
        try
        {
            await foreach (var item in s.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                // After a cancel, a client close or an overflow nothing more may be written; only a shutdown drains.
                if (s.EndedBecause is { } reason && reason != EndReason.Shutdown) return;
                if (item is PushMessage m)
                {
                    await _out.WriteAsync(m.Json).ConfigureAwait(false);
                    log.Push(m.Kind, s.Id, m.Status);
                }
            }

            if (s.EndedBecause == EndReason.Shutdown && s.Kind == SubscriptionKind.ModernListen)
                await _out.WriteAsync(Messages.ListenComplete(s.RawId!)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            hub.Remove(s, EndReason.ClientClosed);
        }
    }

    public void Dispose() => _out.Dispose();
}
