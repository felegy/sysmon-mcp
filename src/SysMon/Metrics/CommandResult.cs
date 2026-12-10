namespace SysMon.Metrics;

/// <summary>Ok is true only for exit code 0 within the timeout. Output is trimmed stdout, or stderr if stdout is empty.</summary>
public sealed record CommandResult(bool Ok, string Output);
