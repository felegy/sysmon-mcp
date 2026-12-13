using System.Text.Json;
using SysMon.Metrics;

namespace SysMon.Protocol.Payloads;

public static class EarlyOomPayload
{
    public const int RecentLogLines = 10;
    public const int MaxKills = 20;

    /// <summary>
    /// <c>recent_log</c> is the last 10 journal lines without the short-iso "time host unit[pid]: " prefix;
    /// <c>kills_in_log</c> counts kill events in all lines read; <c>kills</c> has the newest 20, oldest first.
    /// <c>journal</c> is where the lines came from: following (live follower), read (one-shot) or unreadable;
    /// an empty <c>recent_log</c> alone does not tell "no lines" from "unreadable", this field does.
    /// Each kill also carries who it was (<c>uid</c>, <c>user</c>, <c>ppid</c>, <c>parent</c>, <c>cgroup</c>, <c>unit</c>,
    /// <c>container_id</c>, all nullable) and <c>identified_by</c> (live, snapshot, kernel or null). Never cmdline or environ.
    /// Kills by the kernel OOM killer (<paramref name="kernelKills"/>, from the kernel journal, state in
    /// <c>kernel_journal</c>) are merged into the same list by time; <c>killer</c> tells earlyoom from kernel, and kernel
    /// kills add <c>constraint</c> (memcg, global or null), <c>memcg</c> (the cgroup that hit its limit),
    /// <c>memory_max_mib</c> (its limit, null if unknown) and <c>oom_score_adj</c>.
    /// </summary>
    public static void Write(Utf8JsonWriter w, string active, long? kernelOomKillTotal, string journal, string journalSource,
        Func<EarlyOomKill, KillIdentity?>? identity = null, IReadOnlyList<EarlyOomKill>? kernelKills = null,
        string kernelJournalSource = EarlyOomReader.Unreadable)
    {
        var all = Merge(EarlyOomLogParser.Parse(journal), kernelKills ?? []);
        w.WriteStartObject();
        w.WriteString("active", active);
        PayloadUtil.Long(w, "kernel_oom_kill_total", kernelOomKillTotal);
        w.WriteString("journal", journalSource);
        w.WriteString("kernel_journal", kernelJournalSource);
        w.WriteString("recent_log", EarlyOomLogParser.LastLines(journal, RecentLogLines));
        w.WriteNumber("kills_in_log", all.Count);
        w.WriteStartArray("kills");
        foreach (var k in all.Skip(Math.Max(0, all.Count - MaxKills)))
        {
            w.WriteStartObject();
            w.WriteString("at", k.At);
            w.WriteString("killer", k.Killer);
            w.WriteString("signal", k.Signal);
            w.WriteNumber("pid", k.Pid);
            w.WriteString("name", k.Name);
            PayloadUtil.Long(w, "rss_mib", k.RssMib);
            var id = k.Identity ?? identity?.Invoke(k);
            var uid = id?.Uid ?? k.Uid;
            PayloadUtil.Long(w, "uid", uid);
            Str(w, "user", id?.User);
            PayloadUtil.Long(w, "ppid", id?.Ppid);
            Str(w, "parent", id?.Parent);
            Str(w, "cgroup", id?.Cgroup);
            Str(w, "unit", id?.Unit);
            Str(w, "container_id", id?.ContainerId);
            Str(w, "identified_by", id?.IdentifiedBy);
            Str(w, "constraint", k.Constraint);
            Str(w, "memcg", k.Memcg);
            PayloadUtil.Long(w, "memory_max_mib", k.MemoryMaxMib);
            PayloadUtil.Long(w, "oom_score_adj", k.OomScoreAdj);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>Both kill lists in time order (stable: earlyoom first on equal or unknown times).</summary>
    internal static List<EarlyOomKill> Merge(IReadOnlyList<EarlyOomKill> earlyoom, IReadOnlyList<EarlyOomKill> kernel)
    {
        if (kernel.Count == 0) return [.. earlyoom];
        return [.. earlyoom.Concat(kernel).OrderBy(k => Hooks.HookDecider.TryParseAt(k.At, out var at) ? at : DateTimeOffset.MinValue)];
    }

    private static void Str(Utf8JsonWriter w, string name, string? value)
    {
        if (value is null) w.WriteNull(name);
        else w.WriteString(name, value);
    }
}
