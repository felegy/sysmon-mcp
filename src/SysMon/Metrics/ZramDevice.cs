namespace SysMon.Metrics;

public sealed record ZramDevice(
    string Name, long DiskSizeBytes, long OrigDataBytes, long ComprDataBytes, long MemUsedBytes)
{
    /// <summary>
    /// Below this much stored data the ratio is noise: one same-filled 4 KiB page stored as 64 bytes reads as 64.
    /// </summary>
    public const long MinBytesForRatio = 1024 * 1024;

    /// <summary>Compression ratio (original / compressed); null below <see cref="MinBytesForRatio"/> stored or when nothing is compressed.</summary>
    public double? Ratio => OrigDataBytes >= MinBytesForRatio && ComprDataBytes > 0 ? (double)OrigDataBytes / ComprDataBytes : null;
}
