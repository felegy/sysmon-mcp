using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SysMon.Metrics;
using SysMon.Monitor;

namespace SysMon.Hooks;

/// <summary>The health fields a hook needs: <c>status</c> (ok, warn, critical) and the reasons with their advice lines.</summary>
public sealed record HookHealth(string Status, IReadOnlyList<string> Reasons, string? LastKillAt = null);

/// <summary>What to tell the client: a denial (pre-tool-use only) or context text.</summary>
public sealed record HookOutput(bool Deny, string Text);

public sealed record HookDecision(HookOutput? Output, HookState State);

/// <summary>The decision as a pure function of its inputs: no I/O, no clock, no environment.</summary>
public static class HookDecider
{
    public const int MaxTextChars = 2000;

    /// <summary>Only the first 8 KiB of a command is matched.</summary>
    public const int MaxMatchChars = 8192;
    public static readonly TimeSpan KillWindow = TimeSpan.FromSeconds(120);

    public static bool IsShellTool(HookClientKind client, string? tool) => tool is not null && (client == HookClientKind.Claude
        ? tool == "Bash"
        : tool.Equals("bash", StringComparison.OrdinalIgnoreCase) || tool.Equals("shell", StringComparison.OrdinalIgnoreCase));

    /// <summary>The tools that can start heavy work, a shell or a subagent: only there a warning is worth the context
    /// it takes. An unknown tool (unreadable input) counts too.</summary>
    public static bool CanStartWork(HookClientKind client, string? tool) => tool is null || IsShellTool(client, tool)
        || (client == HookClientKind.Claude ? tool is "Agent" or "Task" : string.Equals(tool, "task", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the command runs something heavy. The command line is cut into its simple commands
    /// (<see cref="ShellCommandSegments"/>); the default pattern must match at the start of one (so
    /// <c>echo docker is great</c> and <c>git commit -m "make it work"</c> are not heavy, <c>cd x &amp;&amp; docker build .</c>
    /// and <c>sudo -E docker run x</c> are). A user pattern (<c>SYSMON_HOOK_HEAVY</c>) is applied unanchored to each
    /// command with its wrappers stripped.
    /// </summary>
    public static bool IsHeavy(Regex heavy, string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        if (command.Length > MaxMatchChars) command = command[..MaxMatchChars];
        try
        {
            var isDefault = heavy.ToString() == HookSettings.DefaultHeavy;
            var matcher = isDefault ? HookSettings.AnchoredDefault : heavy;
            foreach (var segment in ShellCommandSegments.Commands(command))
                if (matcher.IsMatch(isDefault ? ShellCommandSegments.ProgramBasename(segment) : segment)) return true;
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the post hook should ask the earlyoom tool. When health carries <c>last_kill_at</c> (a parsable time) the
    /// answer is exact whatever the status: a kill newer than the last one reported and still inside the 120 s window.
    /// Without it (an older server, or no live journal follower) the old gate applies: the status is not ok now, or a
    /// hook saw a non-ok status within the last 120 s. Pre-tool-use never asks.
    /// </summary>
    public static bool NeedsEarlyOom(HookEvent evt, HookHealth? health, HookState state, DateTimeOffset now)
    {
        if (evt != HookEvent.PostToolUse) return false;
        if (health?.LastKillAt is { } text && TryParseAt(text, out var kill))
            return now - kill <= KillWindow && (state.LastKillAt is not { } reported || kill > reported);
        return health is { Status: not "ok" } || (state.LastNonOkAt is { } seen && now - seen <= KillWindow);
    }

    public static HookDecision Decide(
        HookClientKind client, HookEvent evt, HookInput input, HookHealth? health, IReadOnlyList<EarlyOomKill>? kills,
        HookState state, DateTimeOffset now, HookSettings settings)
    {
        var contextEvent = client == HookClientKind.Claude ? HookEvent.PreToolUse : HookEvent.PostToolUse;
        var next = state;
        var parts = new List<string>();
        if (health is { Status: not "ok" }) next = next with { LastNonOkAt = now };

        if (health is { Status: "warn" or "critical" })
        {
            var critical = health.Status == "critical";
            if (critical && evt == HookEvent.PreToolUse && IsShellTool(client, input.ToolName) && IsHeavy(settings.Heavy, input.Command))
            {
                // Never throttled, and the throttle fields are left alone: the denial is not "context already given".
                return new HookDecision(new HookOutput(true, Clip(DenyText(health))), state with { LastNonOkAt = now });
            }

            if (evt == contextEvent && CanStartWork(client, input.ToolName))
            {
                var changed = state.LastStatus != health.Status;
                // A new kind of problem under the same status is news too: a lasting disk warning must not hide a memory one.
                // Topics add up until the status changes, so a value bouncing around its threshold is not said each time.
                var topics = Topics(health);
                var said = changed ? HookTopics.None : state.Topics;
                var due = state.LastInjectedAt is not { } at || now - at >= settings.Repeat || now < at;
                if (changed || due || (topics & ~said) != 0)
                {
                    parts.Add(ContextText(health));
                    next = next with { LastStatus = health.Status, LastInjectedAt = now, Topics = said | topics };
                }
            }
        }
        else if (health is { Status: "ok" } && state.LastStatus is not null)
        {
            // Recovered: the next warn is a status change again.
            next = next with { LastStatus = null, LastInjectedAt = null, Topics = HookTopics.None };
        }

        if (evt == HookEvent.PostToolUse && kills is not null)
        {
            var (text, newest) = KillText(kills, state.LastKillAt, now);
            if (text is not null)
            {
                parts.Add(text);
                next = next with { LastKillAt = newest };
            }
        }

        return new HookDecision(parts.Count == 0 ? null : new HookOutput(false, Clip(string.Join(' ', parts))), next);
    }

    /// <summary>
    /// The topics of the advice lines; the other reasons carry changing figures. Up to 0.9.0 the memory advice went on after
    /// a semicolon. An advice this version does not know gives no topic, so then only the status counts.
    /// </summary>
    internal static HookTopics Topics(HookHealth h)
    {
        var topics = HookTopics.None;
        foreach (var r in h.Reasons)
        {
            topics |= r switch
            {
                HealthAssessor.Advice or HealthAssessor.RamDropAdvice => HookTopics.Memory,
                HealthAssessor.IoAdvice => HookTopics.Io,
                HealthAssessor.DiskAdvice => HookTopics.Disk,
                HealthAssessor.CpuAdvice => HookTopics.Cpu,
                HealthAssessor.SliceAdvice => HookTopics.Cgroup,
                _ => r.StartsWith(HealthAssessor.Advice + ";", StringComparison.Ordinal) ? HookTopics.Memory : HookTopics.None,
            };
        }

        return topics;
    }

    private static string ContextText(HookHealth h) => $"sysmon: host health is {h.Status}: {Reasons(h)}.";

    private static string DenyText(HookHealth h) =>
        $"sysmon: host health is critical, so this heavy command is refused: {Reasons(h)}. "
        + (OnlyDiskIsCritical(h)
            ? "Waiting does not help: free space on that disk first (cleaning commands are not refused), then retry."
            : "Stop starting new work; wait until health is ok.");

    /// <summary>Of the other problems only memory (of the host or of a watched cgroup) can be critical.</summary>
    private static bool OnlyDiskIsCritical(HookHealth h) =>
        (Topics(h) & (HookTopics.Disk | HookTopics.Memory | HookTopics.Cgroup)) == HookTopics.Disk;

    private static string Reasons(HookHealth h)
    {
        var text = string.Join("; ", h.Reasons.Select(r => Printable(r).Trim().TrimEnd('.')).Where(r => r.Length > 0));
        return text.Length == 0 ? "no reason given" : text;
    }

    /// <summary>
    /// Kills within the last 120 s that are newer than the last reported one. A kill with an unparsable time is
    /// skipped: it can be neither ordered nor aged.
    /// </summary>
    private static (string? Text, DateTimeOffset? Newest) KillText(
        IReadOnlyList<EarlyOomKill> kills, DateTimeOffset? lastReported, DateTimeOffset now)
    {
        var sb = new StringBuilder();
        DateTimeOffset? newest = null;
        foreach (var k in kills)
        {
            if (!TryParseAt(k.At, out var at)) continue;
            if (now - at > KillWindow || (lastReported is { } last && at <= last)) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(k.Killer == EarlyOomKill.KernelKiller
                ? KernelKillText(k)
                : $"earlyoom killed {Quoted(k.Name)} ({Identity(k)}) at {k.At} because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.");
            if (newest is null || at > newest) newest = at;
        }

        return sb.Length == 0 ? (null, null) : (sb.ToString(), newest);
    }

    /// <summary>
    /// The explanation of a kernel OOM kill. A memcg kill (the victim's cgroup hit its own limit) says so and names the
    /// limit when known; a container gets the <c>--memory</c> advice, another cgroup the MemoryMax one. Any other kernel kill
    /// (global or unknown constraint) reads like an earlyoom kill: the machine ran out of memory.
    /// </summary>
    internal static string KernelKillText(EarlyOomKill k)
    {
        var who = $"{Quoted(k.Name)} ({Identity(k)})";
        if (k.Constraint != "memcg")
            return $"the kernel OOM killer killed {who} at {k.At} because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.";
        var container = k.Identity?.ContainerId is { Length: > 0 };
        var limit = k.MemoryMaxMib is { } max ? FormattableString.Invariant($" ({max} MiB)") : "";
        return container
            ? $"the kernel killed {who} because its container hit its memory limit{limit}; this is not a bug in the code: raise the container's --memory or reduce what runs in it."
            : $"the kernel killed {who} because its cgroup hit its memory limit{limit}; this is not a bug in the code: raise the limit (MemoryMax) or reduce what runs in it.";
    }

    /// <summary>
    /// <c>pid 4978, 1661 MiB, uid 0 root, parent "containerd-shim", container eff86e7b774b</c>: the pid always, the rest only
    /// when known (the unit stands in for a missing container id).
    /// </summary>
    internal static string Identity(EarlyOomKill k)
    {
        var parts = new List<string> { FormattableString.Invariant($"pid {k.Pid}") };
        if (k.RssMib is { } rss) parts.Add(FormattableString.Invariant($"{rss} MiB"));
        var id = k.Identity;
        if ((k.Uid ?? id?.Uid) is { } uid)
            parts.Add(id?.User is { Length: > 0 } user ? FormattableString.Invariant($"uid {uid} {Printable(user)}") : FormattableString.Invariant($"uid {uid}"));
        if (id?.Parent is { Length: > 0 } parent) parts.Add("parent " + Quoted(parent));
        if (id?.ContainerId is { Length: > 0 } container) parts.Add("container " + container);
        else if (id?.Unit is { Length: > 0 } unit) parts.Add("unit " + Quoted(unit));
        return string.Join(", ", parts);
    }

    /// <summary>
    /// A name for the agent's context. Processes choose their own names (and users their cgroup names), so this is untrusted
    /// text: only <see cref="Printable"/> characters, in double quotes, with <c>"</c> and <c>\</c> escaped by a backslash.
    /// </summary>
    internal static string Quoted(string name) =>
        "\"" + Printable(name).Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// The text without control characters (including newlines), Unicode line and paragraph separators, invisible format
    /// characters (such as bidi overrides) and unpaired surrogates.
    /// </summary>
    private static string Printable(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            // EnumerateRunes yields U+FFFD for an unpaired surrogate.
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) continue;
            sb.Append(rune);
        }

        return sb.ToString();
    }

    /// <summary>The journal writes <c>2026-12-10T12:15:06+0000</c> (no colon in the offset); both forms are accepted.</summary>
    internal static bool TryParseAt(string? text, out DateTimeOffset at)
    {
        at = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.Length > 5 && (s[^5] is '+' or '-') && char.IsAsciiDigit(s[^1]) && s[^3] != ':') s = s[..^2] + ":" + s[^2..];
        return DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out at);
    }

    private static string Clip(string text) => text.Length <= MaxTextChars ? text : text[..(MaxTextChars - 3)] + "...";
}
