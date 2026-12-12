namespace SysMon.Metrics;

/// <summary>
/// Ok is true only for exit code 0 within the timeout. Output is trimmed stdout, or stderr if stdout is empty.
/// NotRun is true when the command could not be started or timed out (e.g. no systemctl in a chiseled container);
/// the output is then a diagnostic, not the command's own answer. Stderr is the trimmed stderr text whenever the
/// command ran (it may be set even when Output is stdout).
/// </summary>
public sealed record CommandResult(bool Ok, string Output, bool NotRun = false, string Stderr = "");
