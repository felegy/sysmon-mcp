using System.Globalization;
using System.Text.RegularExpressions;

namespace SysMon.Hooks;

/// <summary>Hook tuning from the environment. Only the named variables are read; nothing is enumerated.</summary>
public sealed record HookSettings(Regex Heavy, TimeSpan Repeat, int TimeoutMs, int EarlyOomTimeoutMs)
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);

    public const string DefaultHeavy =
        @"\b(docker|podman|buildah|nerdctl|make|ninja|cargo|go (build|test)|dotnet (build|test|publish)|npm (ci|install|test|run)|pnpm|yarn|pytest|mvn|gradle)\b";

    /// <summary>The default pattern anchored at the start of a command; the default is only ever matched in command position.</summary>
    public static readonly Regex AnchoredDefault = new("^(?:" + DefaultHeavy + ")", RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// The deadline for the health call. It is normally 8-24 ms, but under heavy memory pressure the service answered
    /// in more than 300 ms; the client-side hook timeout is 5 s, so 1 s here plus the earlyoom budget fits.
    /// </summary>
    public const int DefaultTimeoutMs = 1000;

    /// <summary>The earlyoom tool reads the journal (about 0.4 s), so it gets its own, longer deadline.</summary>
    public const int DefaultEarlyOomTimeoutMs = 2000;
    public const int DefaultRepeatSeconds = 120;

    public static HookSettings Load(Func<string, string?> getenv)
    {
        var heavy = getenv("SYSMON_HOOK_HEAVY");
        return new HookSettings(
            CompileHeavy(heavy),
            TimeSpan.FromSeconds(PositiveInt(getenv("SYSMON_HOOK_REPEAT_S"), DefaultRepeatSeconds, allowZero: true)),
            PositiveInt(getenv("SYSMON_HOOK_TIMEOUT_MS"), DefaultTimeoutMs, allowZero: false),
            PositiveInt(getenv("SYSMON_HOOK_EARLYOOM_TIMEOUT_MS"), DefaultEarlyOomTimeoutMs, allowZero: false));
    }

    /// <summary>
    /// The normal backtracking engine (NonBacktracking adds about 1.1 MB to the AOT binary) with a short match
    /// timeout; an empty or invalid pattern gives the default, which has no nested quantifiers.
    /// </summary>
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
        new(pattern, RegexOptions.CultureInvariant, MatchTimeout);

    private static int PositiveInt(string? text, int fallback, bool allowZero) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && (v > 0 || (allowZero && v == 0))
            ? Math.Min(v, 3_600_000)
            : fallback;
}
