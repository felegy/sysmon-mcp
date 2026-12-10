using System.Text.Json;
using SysMon.Metrics;
using SysMon.Monitor;
using SysMon.Protocol;
using SysMon.Protocol.Tools;
using SysMon.Tests.Monitor;

namespace SysMon.Tests.Protocol;

public sealed class ToolTests : IDisposable
{
    private readonly TestRig _rig = new(monitorScript:
    [
        SampleBuilder.Make(availablePct: 50), SampleBuilder.Make(availablePct: 8, some: 25, full: 12, oom: 3),
        SampleBuilder.Make(availablePct: 50, oom: 4),
    ], ticks: 3);

    public void Dispose() => _rig.Dispose();

    private JsonElement Payload(string tool, string args = "{}")
    {
        var doc = _rig.CallTool(tool, args);
        var result = doc.RootElement.GetProperty("result");
        Assert.False(result.GetProperty("isError").GetBoolean(), result.GetRawText());
        return result.GetProperty("structuredContent").Clone();
    }

    [Fact]
    public void All_schemas_parse_and_input_schemas_are_objects()
    {
        Assert.Equal(8, _rig.Registry.Tools.Count);
        foreach (var t in _rig.Registry.Tools)
        {
            using var input = JsonDocument.Parse(t.InputSchema);
            Assert.Equal("object", input.RootElement.GetProperty("type").GetString());
            using var output = JsonDocument.Parse(t.OutputSchema);
            Assert.Equal("object", output.RootElement.GetProperty("type").GetString());
            Assert.False(string.IsNullOrWhiteSpace(t.Title));
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
        }
    }

    [Fact]
    public void Schemas_declare_every_property_the_payload_has()
    {
        foreach (var name in new[] { "health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks" })
        {
            var tool = _rig.Registry.Find(name)!;
            using var schema = JsonDocument.Parse(tool.OutputSchema);
            var declared = schema.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
            var actual = Payload(name).EnumerateObject().Select(p => p.Name).Order().ToArray();
            Assert.Equal(declared, actual);
            var required = schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray();
            Assert.Equal(declared, required);
        }
    }

    [Fact]
    public void Memory_payload_uses_integer_mib_and_one_decimal_percentages()
    {
        var p = Payload("memory");
        Assert.Equal(15754, p.GetProperty("ram_total_mib").GetInt64());
        Assert.Equal(5420, p.GetProperty("ram_available_mib").GetInt64());
        Assert.Equal(34.4, p.GetProperty("ram_available_pct").GetDouble());
        Assert.Equal(15753, p.GetProperty("swap_total_mib").GetInt64());
        Assert.Equal(9020, p.GetProperty("swap_free_mib").GetInt64());
        Assert.Equal(57.3, p.GetProperty("swap_free_pct").GetDouble());
        Assert.DoesNotContain('.', p.GetProperty("ram_total_mib").GetRawText());
    }

    [Fact]
    public void Pressure_payload_has_memory_and_null_for_missing_cpu_and_io()
    {
        var p = Payload("pressure");
        Assert.Equal(JsonValueKind.Null, p.GetProperty("cpu").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("io").ValueKind);
        var some = p.GetProperty("memory").GetProperty("some");
        Assert.Equal(37.12, some.GetProperty("avg10").GetDouble());
        Assert.Equal(22.4, some.GetProperty("avg60").GetDouble());
        Assert.Equal(912345678L, some.GetProperty("total_us").GetInt64());
        Assert.Equal(31.05, p.GetProperty("memory").GetProperty("full").GetProperty("avg10").GetDouble());
    }

    [Fact]
    public void Zram_payload_lists_devices_with_ratio()
    {
        var devices = Payload("zram").GetProperty("devices").EnumerateArray().ToList();
        Assert.Equal(["zram0", "zram1"], devices.Select(d => d.GetProperty("name").GetString()!));
        Assert.Equal(1024, devices[1].GetProperty("disksize_mib").GetInt64());
        Assert.Equal(5566, devices[1].GetProperty("stored_data_mib").GetInt64());
        var ratio = devices[1].GetProperty("ratio");
        Assert.Equal(JsonValueKind.Number, ratio.ValueKind);
        Assert.Equal(Math.Round(ratio.GetDouble(), 2), ratio.GetDouble());
    }

    [Fact]
    public void Load_payload_has_averages_and_cpus()
    {
        var p = Payload("load");
        Assert.Equal(0.56, p.GetProperty("load1").GetDouble());
        Assert.Equal(0.53, p.GetProperty("load5").GetDouble());
        Assert.Equal(0.52, p.GetProperty("load15").GetDouble());
        Assert.Equal(Environment.ProcessorCount, p.GetProperty("cpus").GetInt32());
    }

    [Fact]
    public void Top_processes_defaults_to_ten_and_orders_by_rss()
    {
        var procs = Payload("top_memory_processes").GetProperty("processes").EnumerateArray().ToList();
        Assert.Equal([101, 102, 104, 1, 103], procs.Select(x => x.GetProperty("pid").GetInt32()));
        Assert.Equal("java", procs[0].GetProperty("name").GetString());
        Assert.Equal(2000, procs[0].GetProperty("rss_mib").GetInt64());
        Assert.Equal("3f4a9c1b7e2d", procs[0].GetProperty("container_id").GetString());
        Assert.Equal(JsonValueKind.Null, procs[1].GetProperty("cgroup").ValueKind);
    }

    [Theory]
    [InlineData("{\"n\":2}", 2)]
    [InlineData("{\"n\":0}", 1)]
    [InlineData("{\"n\":-4}", 1)]
    [InlineData("{\"n\":500}", 5)]
    [InlineData("{\"n\":null}", 5)]
    public void Top_processes_clamps_n(string args, int expected)
    {
        Assert.Equal(expected, Payload("top_memory_processes", args).GetProperty("processes").GetArrayLength());
    }

    [Theory]
    [InlineData("{\"n\":\"3\"}")]
    [InlineData("{\"n\":2.5}")]
    [InlineData("{\"n\":true}")]
    [InlineData("{\"n\":[1]}")]
    public void Top_processes_non_integer_n_is_is_error(string args)
    {
        using var doc = _rig.CallTool("top_memory_processes", args);
        var r = doc.RootElement.GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Contains("'n'", r.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Earlyoom_payload_uses_the_runner_and_vmstat()
    {
        var p = Payload("earlyoom");
        Assert.Equal("active", p.GetProperty("active").GetString());
        Assert.Equal(7, p.GetProperty("kernel_oom_kill_total").GetInt64());
        Assert.Equal("earlyoom: mem avail 5000 MiB\nearlyoom: ok", p.GetProperty("recent_log").GetString());
    }

    [Fact]
    public void Peaks_payload_summarises_the_monitor_ring()
    {
        var p = Payload("peaks");
        Assert.Equal(300, p.GetProperty("window_s").GetInt32());
        Assert.Equal(3, p.GetProperty("sample_count").GetInt32());
        Assert.Equal(8.0, p.GetProperty("min_ram_available_pct").GetDouble());
        Assert.Equal(25.0, p.GetProperty("max_psi_some_avg10").GetDouble());
        Assert.Equal(12.0, p.GetProperty("max_psi_full_avg10").GetDouble());
        Assert.Equal("critical", p.GetProperty("worst_status").GetString());
        Assert.Equal(1, p.GetProperty("kernel_oom_kills").GetInt64());
        var t = Assert.Single(p.GetProperty("transitions").EnumerateArray());
        Assert.Equal("ok", t.GetProperty("from").GetString());
        Assert.Equal("critical", t.GetProperty("to").GetString());
        Assert.Equal("2026-01-01T00:00:02.000Z", t.GetProperty("at").GetString());
        Assert.NotEmpty(t.GetProperty("reasons").EnumerateArray());
    }

    [Theory]
    [InlineData("{\"window_s\":1}", 1)]
    [InlineData("{\"window_s\":0}", 1)]
    [InlineData("{\"window_s\":99999}", 3600)]
    [InlineData("{\"window_s\":60}", 60)]
    public void Peaks_clamps_window(string args, int expected)
    {
        Assert.Equal(expected, Payload("peaks", args).GetProperty("window_s").GetInt32());
    }

    [Fact]
    public void Peaks_non_integer_window_is_is_error()
    {
        using var doc = _rig.CallTool("peaks", "{\"window_s\":\"x\"}");
        Assert.True(doc.RootElement.GetProperty("result").GetProperty("isError").GetBoolean());
    }

    [Fact]
    public void Peaks_without_a_monitor_is_is_error()
    {
        using var rig = new TestRig();
        var result = rig.Registry.Find("peaks")!.Run(null);
        Assert.Equal("monitor not running (peaks are recorded only in server mode)", Assert.IsType<ToolError>(result).Message);
    }

    [Fact]
    public void Tools_have_stable_names_in_order()
    {
        Assert.Equal(
            ["health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks"],
            _rig.Registry.Tools.Select(t => t.Name));
        Assert.Null(_rig.Registry.Find("nope"));
    }

    [Fact]
    public void Payload_writers_turn_non_finite_numbers_into_null()
    {
        var bytes = JsonOut.Write(w => SysMon.Protocol.Payloads.LoadPayload.Write(w, new LoadAvg(double.NaN, 1, double.PositiveInfinity), 2));
        using var d = JsonDocument.Parse(bytes);
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("load1").ValueKind);
        Assert.Equal(1, d.RootElement.GetProperty("load5").GetDouble());
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("load15").ValueKind);
    }

    [Fact]
    public void Memory_tool_reports_is_error_when_meminfo_is_missing()
    {
        var empty = Path.Combine(Path.GetTempPath(), "sysmon-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var tool = new MemoryTool(new MetricsReader(new ProcFs(empty)));
            Assert.Equal("meminfo unavailable", Assert.IsType<ToolError>(tool.Run(null)).Message);
            var load = new LoadTool(new MetricsReader(new ProcFs(empty)));
            Assert.IsType<ToolError>(load.Run(null));
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }
}
