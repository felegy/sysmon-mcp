using System.Text.Json;
using SysMon.Monitor;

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
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("psi_io").ValueKind);
        Assert.Equal(JsonValueKind.Array, d.RootElement.GetProperty("disks").ValueKind);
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
            Assert.Equal("ok", d.RootElement.GetProperty("status").GetString());
            Assert.Equal(HealthAssessor.NoPressureNote, Assert.Single(d.RootElement.GetProperty("notes").EnumerateArray()).GetString());
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public void Check_reports_io_pressure_as_a_warning_and_exits_0()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysmon-check-io-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "proc", "pressure"));
        try
        {
            File.Copy(Path.Combine(Root, "proc", "meminfo"), Path.Combine(root, "proc", "meminfo"));
            File.WriteAllText(Path.Combine(root, "proc", "pressure", "io"),
                "some avg10=50.00 avg60=0.00 avg300=0.00 total=1\nfull avg10=40.00 avg60=0.00 avg300=0.00 total=1\n");
            var o = new StringWriter();
            Assert.Equal(0, CheckCommand.Run(root, null, o, new StringWriter()));
            using var d = JsonDocument.Parse(o.ToString());
            Assert.Equal("warn", d.RootElement.GetProperty("status").GetString());
            Assert.Contains(d.RootElement.GetProperty("reasons").EnumerateArray(), r => r.GetString() == "IO PSI full avg10=40.0 (> 20)");
            Assert.Equal(40.0, d.RootElement.GetProperty("psi_io").GetProperty("full").GetProperty("avg10").GetDouble());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Check_with_cpu_warn_opted_in_warns_and_exits_0_even_at_100_percent_while_the_default_only_notes()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysmon-check-cpu-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "proc", "pressure"));
        try
        {
            File.Copy(Path.Combine(Root, "proc", "meminfo"), Path.Combine(root, "proc", "meminfo"));
            File.WriteAllText(Path.Combine(root, "proc", "pressure", "cpu"),
                "some avg10=100.00 avg60=100.00 avg300=90.00 total=1\nfull avg10=100.00 avg60=100.00 avg300=90.00 total=1\n");

            var def = new StringWriter();
            Assert.Equal(0, CheckCommand.Run(root, null, def, new StringWriter()));
            using var d0 = JsonDocument.Parse(def.ToString());
            Assert.Equal("ok", d0.RootElement.GetProperty("status").GetString());
            Assert.Contains("CPU PSI some avg10=100.0", Assert.Single(d0.RootElement.GetProperty("notes").EnumerateArray()).GetString());

            var o = new StringWriter();
            Assert.Equal(0, CheckCommand.Run(root, "cpu_warn=50", o, new StringWriter()));
            using var d = JsonDocument.Parse(o.ToString());
            Assert.Equal("warn", d.RootElement.GetProperty("status").GetString());
            Assert.Contains(d.RootElement.GetProperty("reasons").EnumerateArray(), r => r.GetString() == "CPU PSI some avg60=100.0 (>= 50)");
            Assert.Contains(d.RootElement.GetProperty("reasons").EnumerateArray(), r => r.GetString() == HealthAssessor.CpuAdvice);
            Assert.Equal(100.0, d.RootElement.GetProperty("psi_cpu").GetProperty("some").GetProperty("avg10").GetDouble());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
