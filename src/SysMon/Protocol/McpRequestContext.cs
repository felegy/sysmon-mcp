namespace SysMon.Protocol;

/// <param name="Transport">Where the message came from.</param>
/// <param name="Headers">HTTP request headers (HTTP only). Lookups are case-insensitive.</param>
/// <param name="Session">Legacy session state (stdio only).</param>
public sealed record McpRequestContext(
    TransportKind Transport,
    IReadOnlyDictionary<string, string>? Headers = null,
    LegacySession? Session = null)
{
    /// <summary>Header value by case-insensitive name; null if absent (or not HTTP).</summary>
    public string? Header(string name)
    {
        if (Headers is null) return null;
        if (Headers.TryGetValue(name, out var direct)) return direct;
        foreach (var (key, value) in Headers)
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return value;
        return null;
    }
}
