namespace SysMon.Metrics;

/// <summary>
/// A running <c>journalctl -f</c> child as the follower sees it: a line stream plus a way to stop it. The seam keeps
/// unit tests from spawning real processes.
/// </summary>
public interface IJournalProcess : IDisposable
{
    /// <summary>The next stdout line, or null when the child's output ended (it exited or was killed).</summary>
    Task<string?> ReadLineAsync(CancellationToken ct);

    /// <summary>True once the child's stderr showed it cannot see the system journal (see <see cref="JournalAccess"/>).</summary>
    bool NoAccess { get; }

    /// <summary>Raised (possibly on another thread) when <see cref="NoAccess"/> becomes true.</summary>
    event Action? NoAccessDetected;

    /// <summary>Kills the child and its whole process tree. Never throws.</summary>
    void Kill();
}
