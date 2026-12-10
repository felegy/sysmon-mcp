using System.Text.Json;

namespace SysMon.Tests.Protocol;

public sealed class CheckCommandTests
{
    private static readonly string Root = Path.Combine(Fixture.Dir, "root");

    [Fact]
    public void Check_prints_health_json_and_exits_1_when_critical()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = CheckCommand.Run(Root, null, o, e);
        Assert.Equal(1, code); // the fixture's memory PSI full avg10 is 31.05
        Assert.EndsWith("\n", o.ToString(), StringComparison.Ordinal);
        using var d = JsonDocument.Parse(o.ToString());
        Assert.Equal("critical", d.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("monitor_status").ValueKind);
        Assert.Equal("", e.ToString());
    }

    [Fact]
    public void Check_exits_0_when_not_critical_with_relaxed_thresholds()
    {
        var o = new StringWriter();
        var code = CheckCommand.Run(Root, "psi_full_crit=100,psi_some_warn=100,swap_warn=1", o, new StringWriter());
        Assert.Equal(0, code);
        using var d = JsonDocument.Parse(o.ToString());
        Assert.Equal("ok", d.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public void Check_writes_threshold_parse_errors_to_stderr_and_still_runs()
    {
        var o = new StringWriter();
        var e = new StringWriter();
        CheckCommand.Run(Root, "bogus=1,ram_warn=abc", o, e);
        var err = e.ToString();
        Assert.Contains("threshold 'bogus': unknown key", err, StringComparison.Ordinal);
        Assert.Contains("threshold 'ram_warn'", err, StringComparison.Ordinal);
        Assert.NotEqual("", o.ToString());
    }

    [Fact]
    public void Check_on_an_empty_root_reports_unavailable_memory_without_throwing()
    {
        var empty = Path.Combine(Path.GetTempPath(), "sysmon-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var o = new StringWriter();
            Assert.Equal(0, CheckCommand.Run(empty, null, o, new StringWriter()));
            using var d = JsonDocument.Parse(o.ToString());
            Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("memory").ValueKind);
            Assert.Contains("meminfo unavailable", o.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }
}
