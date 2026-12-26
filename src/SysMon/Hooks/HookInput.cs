using System.Text.Json;

namespace SysMon.Hooks;

/// <summary>The client whose hook protocol is spoken: it decides the input field names and the output shape.</summary>
public enum HookClientKind
{
    Claude,
    Copilot,
}

public enum HookEvent
{
    PreToolUse,
    PostToolUse,
}

/// <summary>What the hook needs from the payload. Everything is optional; unknown fields are ignored.</summary>
public sealed record HookInput(string? EventName, string? ToolName, string? Command, string? SessionId = null,
    string? AgentId = null)
{
    public static HookInput Empty { get; } = new(null, null, null);

    /// <summary>
    /// Claude: <c>hook_event_name</c>, <c>tool_name</c>, <c>tool_input.command</c>. Copilot: <c>toolName</c> and
    /// <c>toolArgs</c>, which is a JSON object or a string holding JSON; the command is its <c>command</c> field.
    /// The session is <c>session_id</c> (Claude) or <c>sessionId</c> (Copilot); null when the client sends none.
    /// Inside a subagent Claude also sends <c>agent_id</c>.
    /// Never throws: anything unreadable gives <see cref="Empty"/> or the fields found so far.
    /// </summary>
    public static HookInput Parse(HookClientKind client, ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Empty;
            return client == HookClientKind.Claude ? ParseClaude(root) : ParseCopilot(root);
        }
        catch (Exception)
        {
            return Empty;
        }
    }

    private static HookInput ParseClaude(JsonElement root)
    {
        string? command = null;
        if (root.TryGetProperty("tool_input", out var ti)) command = CommandOf(ti);
        return new HookInput(Str(root, "hook_event_name"), Str(root, "tool_name"), command, Str(root, "session_id"),
            Str(root, "agent_id"));
    }

    private static HookInput ParseCopilot(JsonElement root)
    {
        string? command = null;
        if (root.TryGetProperty("toolArgs", out var args))
        {
            if (args.ValueKind == JsonValueKind.String)
            {
                try
                {
                    using var inner = JsonDocument.Parse(args.GetString() ?? "");
                    command = CommandOf(inner.RootElement);
                }
                catch (JsonException)
                {
                }
            }
            else
            {
                command = CommandOf(args);
            }
        }

        return new HookInput(Str(root, "hook_event_name") ?? Str(root, "hookEventName"), Str(root, "toolName"), command,
            Str(root, "sessionId") ?? Str(root, "session_id"));
    }

    private static string? CommandOf(JsonElement e) => e.ValueKind == JsonValueKind.Object ? Str(e, "command") : null;

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
