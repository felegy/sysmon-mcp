using System.Text.Json;

namespace SysMon.Protocol.Tools;

public abstract record ToolResult
{
    public static ToolResult Ok(Action<Utf8JsonWriter> write) => new ToolOk(write);

    public static ToolResult Error(string message) => new ToolError(message);
}

/// <param name="Write">Writes the structured payload (one JSON value).</param>
public sealed record ToolOk(Action<Utf8JsonWriter> Write) : ToolResult;

public sealed record ToolError(string Message) : ToolResult;

public interface ITool
{
    string Name { get; }

    string Title { get; }

    /// <summary>
    /// One or two sentences: what the tool is for and when to call it. Many clients put this into the model's context in every
    /// session, so the fields are explained in <see cref="Details"/>.
    /// </summary>
    string Description { get; }

    /// <summary>The full explanation, returned by the <c>describe</c> tool on request.</summary>
    string Details => Description;

    /// <summary>Raw JSON, root type object.</summary>
    string InputSchema { get; }

    /// <summary>Raw JSON describing the structured payload.</summary>
    string OutputSchema { get; }

    /// <summary>Runs the tool. <paramref name="args"/> is the "arguments" object, or null if absent. May throw: the dispatcher turns that into isError.</summary>
    ToolResult Run(JsonElement? args);
}
