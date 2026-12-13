namespace SysMon.Metrics;

/// <summary>The kernel OOM kills and where they came from: <c>following</c>, <c>read</c>, <c>unreadable</c> or <c>absent</c>.</summary>
public readonly record struct KernelRead(IReadOnlyList<KernelOomKill> Kills, string Source);

/// <summary>
/// The kernel OOM kills of this boot. While the <see cref="KernelOomFollower"/> is alive they come from its buffer and no
/// child is started. Otherwise a single-flight one-shot <c>journalctl -k -n 200</c> (at most one child at a time; a success
/// is reused for <see cref="EarlyOomReader.JournalCacheTtl"/>, a failure for <see cref="EarlyOomReader.JournalFailureTtl"/>).
/// </summary>
public sealed class KernelOomReader(
    CommandRunner runner, ProcFs? fs = null, TimeProvider? time = null, KernelOomFollower? follower = null)
{
    private static readonly TimeSpan JournalTimeout = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private KernelRead _cached = new([], EarlyOomReader.Unreadable);
    private DateTimeOffset _ttlEnd = DateTimeOffset.MinValue;

    public KernelRead Read()
    {
        if (!JournalPresence.Exists(fs)) return new KernelRead([], EarlyOomReader.Absent);
        if (follower is not null && follower.TryGetKills(out var followed)) return new KernelRead(followed, EarlyOomReader.Following);

        lock (_gate)
        {
            if (_time.GetUtcNow() < _ttlEnd) return _cached;
            var r = runner.Run("journalctl", ["-k", "-n", "200", "--no-pager", "-o", "short-iso"], JournalTimeout);
            // Without journal access journalctl exits 0 with "-- No entries --" and only a stderr notice.
            var readable = r.Ok && !JournalAccess.IsDenied(r.Stderr);
            var absent = !r.Ok && r.NotRun && r.Output.Contains("No such file or directory", StringComparison.Ordinal);
            _cached = readable ? new KernelRead(Parse(r.Output), EarlyOomReader.Read)
                : new KernelRead([], absent ? EarlyOomReader.Absent : EarlyOomReader.Unreadable);
            _ttlEnd = _time.GetUtcNow() + (readable ? EarlyOomReader.JournalCacheTtl : EarlyOomReader.JournalFailureTtl);
            return _cached;
        }
    }

    /// <summary>The kills in a block of kernel journal text (whole kills only; a single part is taken as it is), at most the newest 50.</summary>
    internal static IReadOnlyList<KernelOomKill> Parse(string text)
    {
        var joiner = new KernelOomJoiner();
        var kills = new List<KernelOomKill>();
        var now = DateTimeOffset.UnixEpoch;
        foreach (var line in text.Split('\n'))
            kills.AddRange(joiner.Add(line.TrimEnd('\r'), now));
        kills.AddRange(joiner.Flush(now, all: true));
        return kills.Count > KernelOomFollower.Capacity ? kills[^KernelOomFollower.Capacity..] : kills;
    }
}
