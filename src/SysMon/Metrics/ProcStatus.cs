namespace SysMon.Metrics;

/// <summary>The fields of /proc/&lt;pid&gt;/status the server uses: Name, VmRSS, PPid and the real uid (null when absent).</summary>
public sealed record ProcStatus(string Name, long RssBytes, int? PPid = null, int? Uid = null);
