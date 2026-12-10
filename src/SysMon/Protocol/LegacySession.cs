namespace SysMon.Protocol;

/// <summary>
/// Legacy state that outlives one request. The stdio transport keeps one instance per process; HTTP passes none
/// (stateless: we never mint an Mcp-Session-Id).
/// </summary>
public sealed class LegacySession
{
    public string? NegotiatedVersion { get; set; }
}
