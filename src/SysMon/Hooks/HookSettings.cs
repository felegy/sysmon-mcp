using System.Globalization;
using System.Text.RegularExpressions;

namespace SysMon.Hooks;

/// <summary>Hook tuning from the environment. Only the named variables are read; nothing is enumerated.</summary>
public sealed record HookSettings(Regex Heavy, TimeSpan Repeat, int TimeoutMs)
{
    public const string DefaultHeavy =
        @"\b(docker|podman|buildah|nerdctl|make|ninja|cargo|go (build|test)|dotnet (build|test|publish)|npm (ci|install|test|run)|pnpm|yarn|pytest|mvn|gradle)\b";

    public const int DefaultTimeoutMs = 300;
    public const int DefaultRepeatSeconds = 120;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    public static HookSettings Load(Func<string, string?> getenv)
    {
        var heavy = getenv("SYSMON_HOOK_HEAVY");
        return new HookSettings(
            CompileHeavy(heavy),
            TimeSpan.FromSeconds(PositiveInt(getenv("SYSMON_HOOK_REPEAT_S"), DefaultRepeatSeconds, allowZero: true)),
            PositiveInt(getenv("SYSMON_HOOK_TIMEOUT_MS"), DefaultTimeoutMs, allowZero: false));
    }

    /// <summary>Non-backtracking (linear time) and with a timeout; an empty or invalid pattern gives the default.</summary>
    public static Regex CompileHeavy(string? pattern)
    {
        if (!string.IsNullOrWhiteSpace(pattern))
        {
            try
            {
                return Build(pattern);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or RegexParseException)
            {
            }
        }

        return Build(DefaultHeavy);
    }

    private static Regex Build(string pattern) =>
        new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, MatchTimeout);

    private static int PositiveInt(string? text, int fallback, bool allowZero) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && (v > 0 || (allowZero && v == 0))
            ? Math.Min(v, 3_600_000)
            : fallback;
}
