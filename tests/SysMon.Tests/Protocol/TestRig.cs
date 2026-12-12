using System.Text;
using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Protocol;

internal sealed class FakeRunner(Func<string, CommandResult> respond) : CommandRunner
{
    public override CommandResult Run(string file, string[] args, TimeSpan timeout) => respond(file);
}

/// <summary>A server over a procfs root with an optional scripted monitor and a fake command runner.</summary>
internal sealed class TestRig : IDisposable
{
    public const string M = "2026-07-28";

    private readonly string? _tmp;

    public ManualTimeProvider Time { get; } = new(SampleBuilder.T0);

    public HealthMonitor? Monitor { get; }

    public McpServer Server { get; }

    public ToolRegistry Registry { get; }

    public HealthService Health { get; }

    /// <param name="calmRoot">Use a root whose fresh status is ok (the fixture's memory PSI is critical).</param>
    /// <param name="monitorScript">Samples the monitor takes on each Tick; null for no monitor.</param>
    public TestRig(bool calmRoot = false, Sample[]? monitorScript = null, int ticks = 0, ITool? extraTool = null,
        DiskExclusion? exclusion = null, Thresholds? thresholds = null)
    {
        var fixtureRoot = Path.Combine(Fixture.Dir, "root");
        var root = fixtureRoot;
        if (calmRoot)
        {
            _tmp = Path.Combine(Path.GetTempPath(), "sysmon-rig-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_tmp, "proc"));
            File.Copy(Path.Combine(fixtureRoot, "proc", "meminfo"), Path.Combine(_tmp, "proc", "meminfo"));
            root = _tmp;
        }

        var reader = new MetricsReader(new ProcFs(root), new Metrics.FakeFsStats(_ => new FsStat(4096, 1000, 250, 5000, 4000)), exclusion);
        var sampler = new Sampler(reader, Time);
        if (monitorScript is not null)
        {
            var i = 0;
            Monitor = new HealthMonitor(() => monitorScript[Math.Min(i++, monitorScript.Length - 1)],
                thresholds ?? Thresholds.Default, new PeakRing(100), Time);
            for (var t = 0; t < ticks; t++)
            {
                Time.Advance(TimeSpan.FromSeconds(1));
                Monitor.Tick();
            }
        }

        Health = new HealthService(sampler, thresholds ?? Thresholds.Default, Monitor);
        var runner = new FakeRunner(file => file == "systemctl"
            ? new CommandResult(true, "active")
            : new CommandResult(true, "earlyoom: mem avail 5000 MiB\nearlyoom: ok"));
        var real = ToolRegistry.Create(reader, new EarlyOomReader(runner), Health, Monitor, Time, d => Time.Advance(d));
        Registry = extraTool is null ? real : new ToolRegistry([.. real.Tools, extraTool]);
        Server = new McpServer(Registry, Health, "9.9.9");
    }

    public void Dispose()
    {
        if (_tmp is not null && Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    // ---- request builders ----

    public static string ModernBody(
        string method, string extraParams = "", string id = "1", string version = M, string? clientInfo = null) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" + id + ",\"method\":\"" + method + "\",\"params\":{" + extraParams
        + "\"_meta\":{\"io.modelcontextprotocol/protocolVersion\":\"" + version
        + "\",\"io.modelcontextprotocol/clientCapabilities\":{}"
        + (clientInfo is null ? "" : ",\"io.modelcontextprotocol/clientInfo\":" + clientInfo) + "}}}";

    public static McpRequestContext ModernHttp(string method, string? name = null) => new(TransportKind.Http,
        new Dictionary<string, string>
        {
            ["mcp-protocol-version"] = M,
            ["mcp-method"] = method,
            ["mcp-name"] = name!,
        }.Where(kv => kv.Value is not null).ToDictionary());

    public static McpRequestContext Stdio { get; } = new(TransportKind.Stdio);

    public static McpRequestContext LegacyHttp(string? version = null) => new(TransportKind.Http,
        version is null ? null : new Dictionary<string, string> { ["mcp-protocol-version"] = version });

    public McpOutcome Send(string json, McpRequestContext ctx) => Server.Handle(Encoding.UTF8.GetBytes(json), ctx);

    /// <summary>Sends a modern tools/call over HTTP with correct headers and returns the parsed result.</summary>
    public JsonDocument CallTool(string tool, string arguments = "{}")
    {
        var body = ModernBody("tools/call", "\"name\":\"" + tool + "\",\"arguments\":" + arguments + ",");
        var reply = Assert.IsType<Reply>(Send(body, ModernHttp("tools/call", tool)));
        Assert.Equal(200, reply.HttpStatus);
        return JsonDocument.Parse(reply.Body);
    }

    public static JsonDocument Json(McpOutcome outcome) => JsonDocument.Parse(Assert.IsType<Reply>(outcome).Body);

    public static Sample[] CritThenOk() =>
    [
        SampleBuilder.Make(availablePct: 5), SampleBuilder.Make(availablePct: 50), SampleBuilder.Make(availablePct: 50),
    ];

}
