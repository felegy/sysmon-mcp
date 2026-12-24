using System.Globalization;

namespace SysMon.Metrics;

/// <summary>
/// One kill by the kernel OOM killer, joined from the kernel's <c>oom-kill:</c> and <c>Killed process</c> lines. Every
/// field but the pid may be missing (an older kernel prints only one of the two lines). <c>Constraint</c> is "memcg"
/// (the process's cgroup hit its own limit), "global" (the machine ran out of memory) or null (unknown, or a cpuset or
/// mempolicy constraint). <c>Memcg</c> is the cgroup that hit its limit (<c>oom_memcg</c>), <c>TaskMemcg</c> the victim's own.
/// </summary>
public sealed record KernelOomKill(
    string? At, int Pid, string Name, string? Constraint, string? Memcg, string? TaskMemcg, int? Uid, long? RssMib,
    int? OomScoreAdj);

/// <summary>Parses single kernel journal lines (<c>journalctl -k -o short-iso</c>). Static and never throws.</summary>
public static class KernelOomLogParser
{
    internal enum PartKind { None, OomKill, Killed }

    /// <summary>What one line says about a kill; all fields optional.</summary>
    internal sealed record Part(
        PartKind Kind, string? At, int Pid, string? Name, string? Constraint, string? Memcg, string? TaskMemcg, int? Uid,
        long? RssKb, int? OomScoreAdj);

    private static readonly Part NotKernelOom = new(PartKind.None, null, 0, null, null, null, null, null, null, null);

    /// <summary>What one line says (kind None for any other line). Use <see cref="KernelOomJoiner"/> to get whole kills.</summary>
    internal static Part ParseLine(string? line)
    {
        try
        {
            if (string.IsNullOrEmpty(line)) return NotKernelOom;
            var at = EarlyOomLogParser.TimestampOf(line);
            var message = MessageOf(line);
            if (message.StartsWith("oom-kill:", StringComparison.Ordinal)) return OomKillLine(message["oom-kill:".Length..], at);
            var k = message.IndexOf("Killed process ", StringComparison.Ordinal);
            if (k >= 0 && (message.StartsWith("Out of memory", StringComparison.Ordinal)
                           || message.StartsWith("Memory cgroup out of memory", StringComparison.Ordinal)))
                return KilledLine(message, k, at);
            return NotKernelOom;
        }
        catch (Exception)
        {
            return NotKernelOom;
        }
    }

    // The text after "<time> <host> kernel: ". A line without that shape is taken as it is.
    private static string MessageOf(string line)
    {
        var marker = line.IndexOf(" kernel: ", StringComparison.Ordinal);
        if (marker >= 0) return line[(marker + " kernel: ".Length)..].TrimEnd();
        return line.TrimEnd();
    }

    // constraint=CONSTRAINT_MEMCG,nodemask=(null),cpuset=...,oom_memcg=/a/b,task_memcg=/a/b,task=python,pid=23508,uid=0
    // The process chooses its name, which may hold commas and "key=value": the name is everything from the first ",task=" to
    // the last ",pid=" (the kernel prints only pid and uid after it) and is cut out before the fields are split.
    private static Part OomKillLine(string rest, string? at)
    {
        const string taskKey = ",task=";
        string? constraint = null, memcg = null, taskMemcg = null, name = null;
        var task = rest.IndexOf(taskKey, StringComparison.Ordinal);
        if (task >= 0)
        {
            var start = task + taskKey.Length;
            var end = rest.LastIndexOf(",pid=", StringComparison.Ordinal);
            if (end < start) end = rest.Length;
            name = rest[start..end];
            rest = rest[..task] + rest[end..];
        }

        int? pid = null, uid = null;
        foreach (var range in rest.AsSpan().Split(','))
        {
            var item = rest.AsSpan()[range].Trim();
            var eq = item.IndexOf('=');
            if (eq <= 0) continue;
            var key = item[..eq];
            var value = item[(eq + 1)..].ToString();
            if (key.SequenceEqual("constraint")) constraint = value switch
            {
                "CONSTRAINT_MEMCG" => "memcg",
                "CONSTRAINT_NONE" => "global",
                _ => null,
            };
            else if (key.SequenceEqual("oom_memcg")) memcg = value.Length > 0 ? value : null;
            else if (key.SequenceEqual("task_memcg")) taskMemcg = value.Length > 0 ? value : null;
            else if (key.SequenceEqual("pid")) pid = Int(value);
            else if (key.SequenceEqual("uid")) uid = Int(value);
        }

        return pid is { } p and > 0
            ? new Part(PartKind.OomKill, at, p, name, constraint, memcg, taskMemcg, uid, null, null)
            : NotKernelOom;
    }

    // "Memory cgroup out of memory: Killed process 23508 (python) total-vm:420980kB, anon-rss:203776kB, file-rss:4216kB,
    //  shmem-rss:0kB, UID:0 pgtables:456kB oom_score_adj:0"
    private static Part KilledLine(string message, int killedAt, string? at)
    {
        var prefix = message[..killedAt];
        var constraint = prefix.StartsWith("Memory cgroup", StringComparison.Ordinal) ? "memcg" : "global";
        var p = killedAt + "Killed process ".Length;
        var s = p;
        while (p < message.Length && char.IsAsciiDigit(message[p])) p++;
        if (p == s || Int(message[s..p]) is not { } pid || pid <= 0) return NotKernelOom;

        // The fields are read only from the text after the name: the process chooses its name, which may look like a field.
        string? name = null;
        var tail = message[p..];
        var open = message.IndexOf('(', p);
        if (open >= 0)
        {
            var close = message.LastIndexOf(") total-vm:", StringComparison.Ordinal);
            if (close < 0) close = message.LastIndexOf(')');
            if (close > open)
            {
                name = message[(open + 1)..close];
                tail = message[(close + 1)..];
            }
        }

        long? rss = null;
        foreach (var key in (string[])["anon-rss:", "file-rss:", "shmem-rss:"])
            if (Kb(tail, key) is { } kb) rss = (rss ?? 0) + kb;
        return new Part(PartKind.Killed, at, pid, name, constraint, null, null, Field(tail, "UID:"), rss, Field(tail, "oom_score_adj:"));
    }

    private static long? Kb(string text, string key)
    {
        var i = text.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        var s = i;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        return i > s && long.TryParse(text.AsSpan(s, i - s), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // "UID:1002" / "oom_score_adj:-900" (the adj may be negative).
    private static int? Field(string text, string key)
    {
        var i = text.IndexOf(key, StringComparison.Ordinal);
        if (i < 0) return null;
        i += key.Length;
        var s = i;
        if (i < text.Length && text[i] == '-') i++;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        return Int(text[s..i]);
    }

    private static int? Int(string text) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : null;
}

/// <summary>
/// Joins the two kernel lines of a kill by pid. They arrive in either order within a moment: the second one completes the
/// kill at once. A kill whose partner does not come (a kernel that prints only one of the lines) is emitted by
/// <see cref="Flush"/> once it is <see cref="MaxWait"/> old, with what that one line says. Not thread-safe (the owner locks).
/// </summary>
internal sealed class KernelOomJoiner
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);
    public const int MaxPending = 64;

    private readonly Dictionary<int, (KernelOomLogParser.Part Part, DateTimeOffset Arrived)> _pending = [];

    public int PendingCount => _pending.Count;

    /// <summary>Feeds one journal line; returns the kills it completes (and any pending ones that grew too old).</summary>
    public IReadOnlyList<KernelOomKill> Add(string? line, DateTimeOffset now)
    {
        var done = new List<KernelOomKill>();
        var part = KernelOomLogParser.ParseLine(line);
        if (part.Kind != KernelOomLogParser.PartKind.None)
        {
            if (_pending.TryGetValue(part.Pid, out var other) && other.Part.Kind != part.Kind)
            {
                _pending.Remove(part.Pid);
                done.Add(Merge(other.Part, part));
            }
            else
            {
                // A repeated part of the same kind replaces the older one (a reused pid).
                if (other.Part is not null) done.Add(Merge(other.Part, null));
                if (_pending.Count >= MaxPending) EvictOldest(done);
                _pending[part.Pid] = (part, now);
            }
        }

        done.AddRange(Flush(now));
        return done;
    }

    /// <summary>Emits the single parts that have waited <see cref="MaxWait"/>; <paramref name="all"/> emits every pending one.</summary>
    public IReadOnlyList<KernelOomKill> Flush(DateTimeOffset now, bool all = false)
    {
        var done = new List<KernelOomKill>();
        foreach (var (pid, (part, arrived)) in _pending.ToArray())
        {
            if (!all && now - arrived < MaxWait && now >= arrived) continue;
            _pending.Remove(pid);
            done.Add(Merge(part, null));
        }

        return done;
    }

    private void EvictOldest(List<KernelOomKill> done)
    {
        var oldest = _pending.MinBy(kv => kv.Value.Arrived);
        _pending.Remove(oldest.Key);
        done.Add(Merge(oldest.Value.Part, null));
    }

    private static KernelOomKill Merge(KernelOomLogParser.Part a, KernelOomLogParser.Part? b)
    {
        var oom = a.Kind == KernelOomLogParser.PartKind.OomKill ? a : b is { Kind: KernelOomLogParser.PartKind.OomKill } ? b : null;
        var killed = a.Kind == KernelOomLogParser.PartKind.Killed ? a : b is { Kind: KernelOomLogParser.PartKind.Killed } ? b : null;
        // The Killed line is the kill itself (its time, rss and oom_score_adj); the oom-kill line adds the cgroups and the constraint.
        var at = killed?.At ?? oom?.At;
        var name = oom?.Name is { Length: > 0 } n ? n : killed?.Name ?? "";
        var constraint = oom?.Constraint ?? killed?.Constraint;
        var memcg = constraint == "memcg" ? oom?.Memcg : null;
        return new KernelOomKill(at, a.Pid, name, constraint, memcg, oom?.TaskMemcg, killed?.Uid ?? oom?.Uid,
            killed?.RssKb is { } kb ? kb / 1024 : null, killed?.OomScoreAdj);
    }
}
