namespace SysMon.Monitor;

/// <summary>
/// Load of the most loaded bottom-layer block device: utilisation (0..100, from io_ticks) and average queue depth
/// (weighted I/O time, null if unavailable), both <b>averaged over a window</b> (about 10 s: the monitor's rolling
/// window, or the standalone sample window), so a short burst does not count like sustained load.
/// <paramref name="Latest"/> and <paramref name="Max10"/> are that newest average; <paramref name="Max60"/> is the
/// highest rolling average seen in the last 60 s. The Queue* values are the same for the queue depth.
/// <paramref name="WindowSeconds"/> is the length of the window behind the newest average.
/// </summary>
public sealed record DiskBusy(
    double Latest, double Max10, double Max60,
    double? QueueLatest = null, double? QueueMax10 = null, double? QueueMax60 = null,
    double? WindowSeconds = null);
