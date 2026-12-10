namespace SysMon.Metrics;

public sealed record MemInfo(long TotalBytes, long AvailableBytes, long SwapTotalBytes, long SwapFreeBytes)
{
    public double AvailablePct => 100.0 * AvailableBytes / TotalBytes;

    public double? SwapFreePct => SwapTotalBytes > 0 ? 100.0 * SwapFreeBytes / SwapTotalBytes : null;
}
