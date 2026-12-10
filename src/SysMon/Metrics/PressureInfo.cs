namespace SysMon.Metrics;

public sealed record PressureInfo(PsiResource? Cpu, PsiResource? Memory, PsiResource? Io);
