namespace SysMon.Monitor;

/// <summary>
/// Utilisation (0..100) of the busiest block device. <paramref name="Latest"/> is the newest window; the two maxima
/// cover the newest windows of the last 10 s and 60 s (they include <paramref name="Latest"/>).
/// </summary>
public sealed record DiskBusy(double Latest, double Max10, double Max60);
