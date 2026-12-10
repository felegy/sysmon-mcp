namespace SysMon.Protocol;

public static class McpErrors
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;
    public const int HeaderMismatch = -32020;
    public const int UnsupportedProtocolVersion = -32022;
    public const int LegacyResourceNotFound = -32002;

    /// <summary>HTTP status for a JSON-RPC error. era is null when it could not be determined. Stdio has no statuses (200).</summary>
    public static int HttpStatus(int code, Era? era, TransportKind transport)
    {
        if (transport != TransportKind.Http) return 200;
        return code switch
        {
            ParseError or InvalidRequest or HeaderMismatch or UnsupportedProtocolVersion => 400,
            MethodNotFound => era == Era.Legacy ? 200 : 404,
            _ => 200,
        };
    }
}
