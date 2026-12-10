namespace SysMon.Protocol;

public static class ProtocolVersions
{
    public const string Modern = "2026-07-28";

    /// <summary>Supported legacy revisions, newest first.</summary>
    public static IReadOnlyList<string> Legacy { get; } = ["2025-11-25", "2025-06-18", "2025-03-26"];

    /// <summary>Modern first, then the legacy ones.</summary>
    public static IReadOnlyList<string> All { get; } = [Modern, "2025-11-25", "2025-06-18", "2025-03-26"];

    /// <summary>What a legacy HTTP request without MCP-Protocol-Version is treated as.</summary>
    public const string LegacyDefault = "2025-03-26";

    public static bool IsSupported(string version) => All.Contains(version);

    public static bool IsLegacy(string version) => Legacy.Contains(version);
}
