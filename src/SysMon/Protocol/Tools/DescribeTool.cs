using System.Text.Json;

namespace SysMon.Protocol.Tools;

/// <summary>
/// Returns the full explanation of a tool on request, so tools/list only has to carry the short one. It knows every tool,
/// also one that SYSMON_TOOLS leaves out of the list.
/// </summary>
public sealed class DescribeTool(IReadOnlyList<ITool> tools) : ITool
{
    public const string ToolName = "describe";

    public string Name => ToolName;

    public string Title => "Tool help";

    public string Description => "Explains the fields and rules of another tool. Only needed when a result is unclear.";

    public string InputSchema => Schemas.DescribeInput;

    public string OutputSchema => Schemas.DescribeOutput;

    public ToolResult Run(JsonElement? args)
    {
        var (name, error) = ToolArgs.OptionalEnum(args, "tool", "", [.. tools.Select(t => t.Name)]);
        if (error is null && name.Length == 0) error = $"argument 'tool' is required, one of: {string.Join(", ", tools.Select(t => t.Name))}";
        if (error is not null) return ToolResult.Error(error);
        var tool = tools.First(t => t.Name == name);
        return ToolResult.Ok(w =>
        {
            w.WriteStartObject();
            w.WriteString("tool", tool.Name);
            w.WriteString("description", tool.Details);
            w.WriteEndObject();
        });
    }
}
