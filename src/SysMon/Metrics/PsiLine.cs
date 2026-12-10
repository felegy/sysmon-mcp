namespace SysMon.Metrics;

public sealed record PsiLine(double Avg10, double Avg60, double Avg300, long TotalUs);
