using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SysMon.Metrics;

namespace SysMon.Hooks;

/// <summary>The health fields a hook needs: <c>status</c> (ok, warn, critical) and the reasons with their advice lines.</summary>
public sealed record HookHealth(string Status, IReadOnlyList<string> Reasons);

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

    public static bool IsHeavy(Regex heavy, string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        if (command.Length > MaxMatchChars) command = command[..MaxMatchChars];
        try
        {
            return heavy.IsMatch(command);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the post hook should ask the (slow, journal-reading) earlyoom tool: the status is not ok now, or a hook
    /// saw a non-ok status within the last 120 s. Kills happen while the status is critical or shortly before it
    /// recovers. Pre-tool-use never asks.
    /// </summary>
    public static bool NeedsEarlyOom(HookEvent evt, HookHealth? health, HookState state, DateTimeOffset now) =>
        evt == HookEvent.PostToolUse
        && (health is { Status: not "ok" } || (state.LastNonOkAt is { } seen && now - seen <= KillWindow));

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

            if (evt == contextEvent)
            {
                var changed = state.LastStatus != health.Status;
                var due = state.LastInjectedAt is not { } at || now - at >= settings.Repeat || now < at;
                if (changed || due)
                {
                    parts.Add(ContextText(health));
                    next = next with { LastStatus = health.Status, LastInjectedAt = now };
                }
            }
        }
        else if (health is { Status: "ok" } && state.LastStatus is not null)
        {
            // Recovered: the next warn is a status change again.
            next = next with { LastStatus = null, LastInjectedAt = null };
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

    private static string ContextText(HookHealth h) => $"sysmon: host health is {h.Status}: {Reasons(h)}.";

    private static string DenyText(HookHealth h) =>
        $"sysmon: host health is critical, so this heavy command is refused: {Reasons(h)}. Stop starting new work; wait until health is ok.";

    private static string Reasons(HookHealth h)
    {
        var text = string.Join("; ", h.Reasons.Select(r => r.Trim().TrimEnd('.')).Where(r => r.Length > 0));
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
            var rss = k.RssMib is { } r ? $", {r.ToString(CultureInfo.InvariantCulture)} MiB" : "";
            sb.Append(CultureInfo.InvariantCulture,
                $"earlyoom killed {k.Name} (pid {k.Pid.ToString(CultureInfo.InvariantCulture)}{rss}) at {k.At} because the machine ran out of memory; this is not a bug in the code. Reduce parallelism and retry.");
            if (newest is null || at > newest) newest = at;
        }

        return sb.Length == 0 ? (null, null) : (sb.ToString(), newest);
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
