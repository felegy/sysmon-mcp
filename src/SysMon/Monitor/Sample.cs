using SysMon.Metrics;

namespace SysMon.Monitor;

public sealed record Sample(DateTimeOffset At, MemInfo? Memory, PsiResource? MemoryPressure, long? OomKillTotal);
