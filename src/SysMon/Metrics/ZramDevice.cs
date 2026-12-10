namespace SysMon.Metrics;

public sealed record ZramDevice(
    string Name, long DiskSizeBytes, long OrigDataBytes, long ComprDataBytes, long MemUsedBytes)
{
    /// <summary>Compression ratio (original / compressed); null when nothing is compressed.</summary>
    public double? Ratio => ComprDataBytes > 0 ? (double)OrigDataBytes / ComprDataBytes : null;
}
