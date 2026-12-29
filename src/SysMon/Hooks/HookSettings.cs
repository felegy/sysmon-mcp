using System.Globalization;
using System.Text.RegularExpressions;

namespace SysMon.Hooks;

/// <summary>Hook tuning from the environment. Only the named variables are read; nothing is enumerated.</summary>
/// <param name="Heavy">What a critical status refuses. Built on first use, because most hook calls never need it.</param>
public sealed record HookSettings(Lazy<Regex> Heavy, TimeSpan Repeat, int TimeoutMs, int EarlyOomTimeoutMs)
{
    /// <summary>
    /// Wall-clock time for one command. A match takes well below 1 ms, but at critical the machine may be so short of memory that
    /// the kernel drops pages of the hook while it runs, and each one has to be read from the disk again. A match that runs out of
    /// time counts as not heavy, so a short limit let heavy commands pass just then.
    /// </summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    // One shell word; a quoted part may hold spaces.
    private const string Word = @"(?>(?:""(?:[^""\\]|\\[\s\S])*""|'[^']*'|\\[\s\S]|[^\s""'\\])+)";

    // Options between the words of a command, each with an optional separate value: " -f 'my x.yml' --debug".
    private const string Options = @"(?:\s+(?=-)" + Word + @"(?:\s+(?!-)" + Word + ")?)*";
    private const string End = @"(?=[\s<>]|$)";

    // Nothing but redirections up to the end of the command.
    private const string Rest = @"(?:\s*(?>[0-9]*[<>]+\s*(?:" + Word + @")?))*\s*$";

    // A lone flag that asks the tool about itself and starts nothing. After a subcommand only --help does: --version can
    // reach the program that is started ("dotnet run --version"), and -V has other meanings ("docker compose up -V").
    private const string Help = @"\s+(?:--help|-h)" + Rest;
    private const string HelpOrVersion = @"\s+(?:--help|-h|--version)" + Rest;

    // Subcommands that clean, list or explain. They are read with the options that take a value (OptionsOf), so that
    // the value cannot pass for the subcommand: "pnpm --filter list build" is a build.
    private const string OptionsOf = @"(?>(?:\s+(?>(?:";
    private const string OptionsEnd = @")\s+" + Word + "|(?=-)" + Word + "))*)";
    private const string LightCargo =
        @"(?:\s+\+" + Word + ")?" + OptionsOf + "-C|-Z|--config|--color|--explain" + OptionsEnd
        + @"(?:\s+(?:clean|fmt|tree|metadata|search|info|help|version|locate-project|pkgid|read-manifest|uninstall)" + End
        + @"|\s+" + Word + Help + "|" + Rest + ")";

    // Of pnpm and yarn only the own commands explain themselves: "yarn test --help" runs the script and gives it the flag.
    private const string LightPnpm =
        OptionsOf + "-C|--dir|-F|--filter|--filter-prod|--reporter|--loglevel|--workspace-concurrency" + OptionsEnd
        + @"(?:\s+(?:store\s+(?:prune|status|path)|cache|ls|ll|la|list|why|outdated|licenses|audit|root|bin|config|help)" + End
        + @"|\s+(?:add|create|dlx|fetch|i|install|rebuild|remove|run|up|update)" + Help + ")";
    private const string LightYarn =
        OptionsOf + "--cwd" + OptionsEnd + @"(?:\s+workspace\s+" + Word + ")?"
        + @"(?:\s+(?:cache|why|explain|list|info|outdated|licenses|bin|config|help)" + End
        + @"|\s+(?:add|create|dlx|exec|global|install|remove|run|up|upgrade)" + Help + ")";

    // Build tools take several goals in one command; every one of them has to be harmless.
    private const string Goal = @"\s+(?:(?:dist|mostly|real|very)?clean|maintainer-clean|help)" + End;
    private const string NoGoal =
        @"\s+(?>(?:-C|-f|-I|-o|-W|--directory|--file|--makefile|-p|-pl|--projects|--project-dir)\s+" + Word
        + @"|-[jl]\s+(?:[0-9.]+|\$)" + End + "|(?=-|[A-Za-z_][A-Za-z0-9_]*[:+?]?=)" + Word + ")";
    private const string LightGoals = "(?:" + NoGoal + ")*" + Goal + "(?:" + Goal + "|" + NoGoal + ")*" + Rest;
    private const string AnyWords = @"(?:\s+" + Word + @")*?\s+";

    /// <summary>
    /// What a critical status refuses: commands that start work. Of the container tools only the subcommands that start, build
    /// or fetch something count, so an agent can always look (<c>ps</c>, <c>logs</c>) and free memory (<c>stop</c>, <c>kill</c>,
    /// <c>rm</c>, <c>compose down</c>). The build tools and package managers pass when they only clean, list or explain, or
    /// run dry. Launchers (<c>uv run</c>, <c>npx</c>, ...) are looked through. A lone version or help flag is not heavy if the
    /// tool answers it itself; <c>-V</c> does that only for cargo and pytest.
    /// </summary>
    public const string DefaultHeavy =
        @"(?:(?:(?:uv|poetry|pipenv|pdm)" + Options + @"\s+run|npm" + Options + @"\s+(?:exec|x)|npx|bunx|uvx)" + Options + @"\s+)?(?:(?:"
        + @"(?:docker|podman|nerdctl)" + Options + @"\s+(?:(?:container|image|builder|buildx|pod)" + Options + @"\s+)?"
        + @"(?:run|build|bake|create|start|restart|unpause|exec|pull|push|load|import|commit)"
        + @"|(?:docker|podman|nerdctl)" + Options
        + @"\s+(?:service\s+(?:create|scale|update)|stack\s+(?:deploy|up)|kube\s+play|play\s+kube)"
        + @"|(?:(?:docker|podman|nerdctl)" + Options + @"\s+compose|docker-compose|podman-compose)" + Options
        + @"\s+(?:up|run|build|create|start|restart|unpause|exec|pull|push|watch|scale)"
        + @"|buildah" + Options + @"\s+(?:build|bud|run|from|pull|push|commit)"
        + @"|go" + Options + @"\s+(?:build|test|run|install)"
        + @"|dotnet" + Options + @"\s+(?:build|publish|run|restore|pack)"
        + @"|(?:npm|bun)" + Options
        + @"\s+(?:ci|clean-install|install|i|add|install-test|it|install-ci-test|cit|test|tst|t|run|run-script|start|restart|rebuild|update|build)"
        + @"|playwright" + Options + @"\s+test"
        + @"|cmake\s+--build(?!" + AnyWords + @"(?:--target|-t)\s+clean" + Rest + ")"
        + ")" + End + "(?!" + Help + ")"
        + @"|bun" + Options + @"\s+(?:start|restart)" + End // scripts, which get the flag themselves
        + @"|dotnet" + Options + @"\s+test" + End // with Microsoft.Testing.Platform it builds first, to ask the tests for their options
        + @"|(?:python[0-9.]*" + Options + @"\s+-m\s+(?:pytest(?!\s+-V" + Rest + ")|tox|build|unittest)"
        + @"|ctest(?!" + AnyWords + "(?:-N|--show-only)" + End + ")"
        + @"|make(?!" + LightGoals + "|" + AnyWords + "(?:-n|--dry-run|--just-print|--recon|-q|--question)" + End + @"|\s+-v" + Rest + ")"
        + @"|ninja(?!" + LightGoals + "|" + AnyWords + "(?:-n|-t)" + End + ")"
        + @"|(?:mvnw?|gradlew?)(?!" + LightGoals + @"|\s+(?:--stop|-v)" + Rest + ")"
        + @"|cargo(?!" + LightCargo + ")"
        + @"|pnpm(?!" + LightPnpm + @"|\s+-v" + Rest + ")"
        + @"|yarn(?!" + LightYarn + @"|\s+-v" + Rest + ")"
        + @"|(?:jest|vitest)(?!\s+-v" + Rest + ")"
        + @"|pytest(?!\s+-V" + Rest + ")|tox)" + End + "(?!" + HelpOrVersion + "))";

    /// <summary>
    /// The default pattern anchored at the start of a command; the default is only ever matched in command position. Built on
    /// first use: it is long, and building it takes about half a MiB, which a machine short of memory may not have for the hook.
    /// </summary>
    private static readonly Lazy<Regex> AnchoredDefault = new(() => Build("^(?:" + DefaultHeavy + ")"));

    /// <summary>Whether <paramref name="heavy"/> is the built-in pattern. Does not build it only to compare.</summary>
    public static bool IsDefault(Regex heavy) => AnchoredDefault.IsValueCreated && ReferenceEquals(heavy, AnchoredDefault.Value);

    /// <summary>
    /// The deadline for the health call. It is normally 8-24 ms, but under heavy memory pressure the service answered
    /// in more than 300 ms; the client-side hook timeout is 15 s, so 1 s here plus the earlyoom budget fits.
    /// </summary>
    public const int DefaultTimeoutMs = 1000;

    /// <summary>The earlyoom tool reads the journal (about 0.4 s), so it gets its own, longer deadline.</summary>
    public const int DefaultEarlyOomTimeoutMs = 2000;

    /// <summary>Without SYSMON_HOOK_REPEAT_S an unchanged status is not repeated: what was said stays in the agent's context.</summary>
    public static readonly TimeSpan NoRepeat = TimeSpan.MaxValue;

    public static HookSettings Load(Func<string, string?> getenv)
    {
        var heavy = getenv("SYSMON_HOOK_HEAVY");
        return new HookSettings(
            new Lazy<Regex>(() => CompileHeavy(heavy)),
            PositiveInt(getenv("SYSMON_HOOK_REPEAT_S"), -1, allowZero: true) is var repeat and >= 0 ? TimeSpan.FromSeconds(repeat) : NoRepeat,
            PositiveInt(getenv("SYSMON_HOOK_TIMEOUT_MS"), DefaultTimeoutMs, allowZero: false),
            PositiveInt(getenv("SYSMON_HOOK_EARLYOOM_TIMEOUT_MS"), DefaultEarlyOomTimeoutMs, allowZero: false));
    }

    /// <summary>
    /// The normal backtracking engine (NonBacktracking adds about 1.1 MB to the AOT binary) with a match
    /// timeout; an empty or invalid pattern gives the default. Its option loops start each round at a new
    /// "-" word, so they cannot backtrack exponentially.
    /// </summary>
    public static Regex CompileHeavy(string? pattern)
    {
        if (!string.IsNullOrWhiteSpace(pattern) && pattern != DefaultHeavy)
        {
            try
            {
                return Build(pattern);
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or RegexParseException)
            {
            }
        }

        return AnchoredDefault.Value;
    }

    private static Regex Build(string pattern) =>
        new(pattern, RegexOptions.CultureInvariant, MatchTimeout);

    private static int PositiveInt(string? text, int fallback, bool allowZero) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var v) && (v > 0 || (allowZero && v == 0))
            ? Math.Min(v, 3_600_000)
            : fallback;
}
