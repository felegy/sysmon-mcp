namespace SysMon.Metrics;

/// <summary>The server's own memory from /proc/self/status: resident set now and its high-water mark (VmHWM), in bytes.</summary>
public sealed record ServerMemory(long RssBytes, long PeakBytes);
