namespace SysMon.Metrics;

/// <summary>Recognises journalctl's "you cannot see the system journal" notices on stderr.</summary>
public static class JournalAccess
{
    /// <summary>True if the text contains a journalctl no-access notice (case-insensitive). Never throws.</summary>
    public static bool IsDenied(string? stderr) =>
        !string.IsNullOrEmpty(stderr)
        && (stderr.Contains("not seeing messages from other users and the system", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("insufficient permissions", StringComparison.OrdinalIgnoreCase));
}
