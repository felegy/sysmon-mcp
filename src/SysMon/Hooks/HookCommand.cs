using System.Globalization;
using System.Net;
using System.Text;
using SysMon.Hosting;

namespace SysMon.Hooks;

/// <summary>
/// <c>sysmon-mcp --hook &lt;claude|copilot&gt; &lt;pre-tool-use|post-tool-use&gt; [--config FILE]</c>: reads the hook JSON from stdin, asks the
/// running service, and prints one JSON object or nothing. The exit code is always 0: Copilot fails closed on a
/// non-zero preToolUse exit, so every failure (timeout, refused connection, bad reply, exception) fails open.
/// </summary>
public static class HookCommand
{
    public const int MaxInputBytes = 1024 * 1024;
    public const int MaxTokenFileBytes = 4096;
    private static readonly TimeSpan StdinTimeout = TimeSpan.FromSeconds(1);

    public static bool TryParseArgs(string[] args, out HookClientKind client, out HookEvent evt, out string? configFile)
    {
        client = default;
        evt = default;
        configFile = null;
        if (args.Length is not (3 or 5) || args[0] != "--hook") return false;
        if (args.Length == 5)
        {
            if (args[3] != "--config" || !Path.IsPathRooted(args[4])) return false;
            configFile = args[4];
        }

        switch (args[1])
        {
            case "claude": client = HookClientKind.Claude; break;
            case "copilot": client = HookClientKind.Copilot; break;
            default: return false;
        }

        switch (args[2])
        {
            case "pre-tool-use": evt = HookEvent.PreToolUse; break;
            case "post-tool-use": evt = HookEvent.PostToolUse; break;
            default: return false;
        }

        return true;
    }

    /// <summary>
    /// Only named variables are read through <paramref name="getenv"/>; the environment is never enumerated. With a
    /// <paramref name="configFile"/> the environment is not used at all (see <see cref="HookConfigFile"/>); without one the
    /// address must be local, because a project can set the environment.
    /// </summary>
    public static async Task<int> RunAsync(
        HookClientKind client, HookEvent evt, Stream stdin, TextWriter stdout, TextWriter stderr,
        Func<string, string?> getenv, TimeProvider time, string? stateRoot = null,
        string? configFile = null, uint configOwner = 0)
    {
        try
        {
            // Separate, short deadline: if a client kept stdin open, the hook must not hang until the client's own
            // hook timeout. Hook payloads are tiny and arrive at once, so one second is generous.
            using var stdinDeadline = new CancellationTokenSource(StdinTimeout);
            var input = HookInput.Parse(client, await ReadCappedAsync(stdin, stdinDeadline.Token).ConfigureAwait(false));
            if (configFile is not null)
            {
                getenv = HookConfigFile.Load(configFile, configOwner);
                stateRoot ??= UserRuntimeDir(UnixOwner.CurrentUid());
            }

            var settings = HookSettings.Load(getenv);

            var address = ListenAddress.Parse(NonEmpty(getenv("SYSMON_LISTEN")) ?? SysMonConfig.DefaultListen, out var listenError);
            if (address is null) throw new HookException("SYSMON_LISTEN: " + listenError);
            if (configFile is null && address is ListenAddress.Tcp tcp && !IPAddress.IsLoopback(HookClient.ConnectAddress(tcp.Address)))
                throw new HookException("SYSMON_LISTEN from the environment must be a loopback address or a Unix socket; use --config for another one");
            var token = ReadToken(getenv);

            // Every hook asks health first (fast, normally 8-24 ms). Its failure fails the hook open.
            var health = await new HookClient(address, token, TimeSpan.FromMilliseconds(settings.TimeoutMs))
                .GetHealthAsync(CancellationToken.None).ConfigureAwait(false);

            var store = new HookStateStore(client, stateRoot ?? NonEmpty(getenv("XDG_RUNTIME_DIR")), UnixOwner.CurrentUid(), input.SessionId, input.AgentId);
            var state = store.Load();

            // The earlyoom tool reads the journal (about 0.4 s), so it is called only when it can matter, with its own
            // budget. If it fails, the rest of the hook (for example Copilot's warn context) still goes out.
            IReadOnlyList<Metrics.EarlyOomKill>? kills = null;
            if (HookDecider.NeedsEarlyOom(evt, health, state, time.GetUtcNow()))
            {
                try
                {
                    kills = await new HookClient(address, token, TimeSpan.FromMilliseconds(settings.EarlyOomTimeoutMs))
                        .GetKillsAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    var why = e is HookException ? e.Message : "unexpected " + e.GetType().Name;
                    Warn(stderr, "earlyoom check failed (" + why + "); continuing without the kill explainer");
                }
            }

            var decision = HookDecider.Decide(client, evt, input, health, kills, state, time.GetUtcNow(), settings);
            if (decision.State != state) store.Save(decision.State);

            if (decision.Output is { } output)
            {
                stdout.Write(HookWriter.Render(client, evt, input.EventName, output));
                stdout.Write('\n');
                stdout.Flush();
            }
        }
        catch (HookException e)
        {
            Fail(stderr, e.Message);
        }
        catch (Exception e)
        {
            // The type only: a message could quote something we do not want in a log.
            Fail(stderr, "unexpected " + e.GetType().Name);
        }

        return 0;
    }

    private static void Fail(TextWriter stderr, string message) => Warn(stderr, message + "; continuing without health context");

    private static void Warn(TextWriter stderr, string message)
    {
        try
        {
            stderr.WriteLine("sysmon-mcp hook: " + message);
        }
        catch (Exception)
        {
        }
    }

    // What XDG_RUNTIME_DIR normally is, without asking the environment; the store checks the owner of what it creates there.
    private static string? UserRuntimeDir(uint uid)
    {
        var dir = "/run/user/" + uid.ToString(CultureInfo.InvariantCulture);
        return Directory.Exists(dir) ? dir : null;
    }

    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string? ReadToken(Func<string, string?> getenv)
    {
        if (NonEmpty(getenv("SYSMON_TOKEN")) is { } direct) return direct;
        if (NonEmpty(getenv("SYSMON_TOKEN_FILE")) is not { } path) return null;
        try
        {
            // A regular file only (not /dev/zero or a FIFO), at most 4 KiB.
            if (!UnixOwner.IsRegularFile(path)) throw new HookException("SYSMON_TOKEN_FILE is not a regular file");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[MaxTokenFileBytes + 1];
            var n = 0;
            int r;
            while (n < buffer.Length && (r = fs.Read(buffer, n, buffer.Length - n)) > 0) n += r;
            if (n > MaxTokenFileBytes) throw new HookException("SYSMON_TOKEN_FILE is larger than 4 KiB");
            var text = Encoding.UTF8.GetString(buffer, 0, n).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (HookException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new HookException("cannot read SYSMON_TOKEN_FILE");
        }
    }

    private static async Task<byte[]> ReadCappedAsync(Stream stdin, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            // WaitAsync: a console stream's read may block and ignore the token; this still returns at the deadline.
            int n;
            try
            {
                n = await stdin.ReadAsync(buffer, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw new HookException("timed out reading hook input");
            }

            if (n == 0) break;
            if (ms.Length + n > MaxInputBytes) throw new HookException("hook input is larger than 1 MiB");
            ms.Write(buffer, 0, n);
        }

        return ms.ToArray();
    }
}
