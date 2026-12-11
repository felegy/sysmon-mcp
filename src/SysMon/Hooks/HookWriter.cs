using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SysMon.Hooks;

/// <summary>The client-specific JSON on stdout. Exactly one object, built with Utf8JsonWriter.</summary>
public static class HookWriter
{
    /// <param name="eventName">Claude: the <c>hook_event_name</c> of the input, if any.</param>
    public static string Render(HookClientKind client, HookEvent evt, string? eventName, HookOutput output)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            if (client == HookClientKind.Claude)
            {
                w.WriteStartObject("hookSpecificOutput");
                w.WriteString("hookEventName", ClaudeEventName(evt, eventName));
                if (output.Deny && evt == HookEvent.PreToolUse)
                {
                    w.WriteString("permissionDecision", "deny");
                    w.WriteString("permissionDecisionReason", output.Text);
                }
                else
                {
                    w.WriteString("additionalContext", output.Text);
                }

                w.WriteEndObject();
            }
            else if (output.Deny && evt == HookEvent.PreToolUse)
            {
                w.WriteString("permissionDecision", "deny");
                w.WriteString("permissionDecisionReason", output.Text);
            }
            else
            {
                w.WriteString("additionalContext", output.Text);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string ClaudeEventName(HookEvent evt, string? fromInput)
    {
        var known = evt == HookEvent.PreToolUse
            ? fromInput == "PreToolUse"
            : fromInput is "PostToolUse" or "PostToolUseFailure";
        return known ? fromInput! : evt == HookEvent.PreToolUse ? "PreToolUse" : "PostToolUse";
    }
}
