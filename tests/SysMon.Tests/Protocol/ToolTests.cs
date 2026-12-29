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
        Assert.Equal(12, _rig.Registry.Tools.Count);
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
        foreach (var name in new[] { "health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks", "disk", "containers", "events" })
        {
            var tool = _rig.Registry.Find(name)!;
            using var schema = JsonDocument.Parse(tool.OutputSchema);
            var declared = schema.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray();
            var required = schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).Order().ToArray();
            if (name is "health" or "containers" or "events")
            {
                // "truncated" only appears when it is true.
                Assert.Equal(declared.Where(n => n != "truncated"), Payload(name, "{\"detail\":true}").EnumerateObject().Select(p => p.Name).Order());
                var compact = Payload(name).EnumerateObject().Select(p => p.Name).ToArray();
                Assert.All(compact, n => Assert.Contains(n, declared));
                Assert.All(required, n => Assert.Contains(n, compact));
                continue;
            }

            Assert.Equal(declared, Payload(name).EnumerateObject().Select(p => p.Name).Order().ToArray());
            Assert.Equal(declared, required);
        }
    }

    [Fact]
    public void Disk_payload_lists_real_mounts_sorted_with_hidden_ones_null()
    {
        var mounts = Payload("disk").GetProperty("mounts").EnumerateArray().ToArray();
        Assert.Equal(["/mnt/My Disk", "/oem", "/root", "/srv/b", "/usr/local"],
            mounts.Select(m => m.GetProperty("mount").GetString()));
        var hidden = mounts[2];
        Assert.False(hidden.GetProperty("visible").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("size_mib").ValueKind);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("error").ValueKind);
        var local = mounts[4];
        Assert.True(local.GetProperty("visible").GetBoolean());
        Assert.Equal("ext4", local.GetProperty("fs_type").GetString());
        Assert.Equal(25.0, local.GetProperty("avail_pct").GetDouble());
        Assert.Equal(80.0, local.GetProperty("inodes_free_pct").GetDouble());
        Assert.Equal(5000, local.GetProperty("inodes_total").GetInt64());
        Assert.Equal(4, local.GetProperty("bind_mounts").GetInt32());
        Assert.True(local.GetProperty("docker_data").GetBoolean());
        Assert.Equal(JsonValueKind.Number, local.GetProperty("size_mib").ValueKind);
    }

    [Fact]
    public void Disk_payload_lists_every_mount_and_flags_the_excluded_ones()
    {
        var mounts = Payload("disk").GetProperty("mounts").EnumerateArray().ToArray();
        Assert.All(mounts, m => Assert.True(m.TryGetProperty("excluded", out _)));
        Assert.True(mounts.Single(m => m.GetProperty("mount").GetString() == "/oem").GetProperty("excluded").GetBoolean());
        Assert.Equal(1, mounts.Count(m => m.GetProperty("excluded").GetBoolean()));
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
    public void Zram_payload_writes_null_ratio_for_empty_device()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
            SysMon.Protocol.Payloads.ZramPayload.Write(w, [new ZramDevice("zram0", 1048576, 0, 0, 65536)]);
        using var doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("devices")[0].GetProperty("ratio").ValueKind);
    }

    [Fact]
    public void Earlyoom_payload_with_kills_matches_schema_shape()
    {
        var journal = Fixture.Read("earlyoom-journal.txt");
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
            SysMon.Protocol.Payloads.EarlyOomPayload.Write(w, "active", 7, journal, "read");
        using var doc = JsonDocument.Parse(ms.ToArray());
        var p = doc.RootElement;
        Assert.Equal(4, p.GetProperty("kills_in_log").GetInt32());
        var kills = p.GetProperty("kills");
        Assert.Equal(4, kills.GetArrayLength());
        Assert.Equal("SIGKILL", kills[0].GetProperty("signal").GetString()); // SIGTERM and SIGKILL, one kill
        Assert.Equal("stress-ng", kills[0].GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, kills[3].GetProperty("at").ValueKind);
        Assert.Equal(JsonValueKind.Null, kills[2].GetProperty("rss_mib").ValueKind);
        var lines = p.GetProperty("recent_log").GetString()!.Split('\n');
        Assert.Equal(9, lines.Length);
        Assert.Equal("process 1234 exited", lines[^1]);
        Assert.DoesNotContain("earlyoom[", string.Join('\n', lines), StringComparison.Ordinal);
    }

    [Fact]
    public void Earlyoom_kills_are_capped_at_20_newest_last()
    {
        var journal = string.Join('\n', Enumerable.Range(1, 30)
            .Select(i => $"2026-12-10T12:00:00+0000 vm earlyoom[1]: sending SIGTERM to process {i} \"p\": badness 1, VmRSS 1 MiB"));
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
            SysMon.Protocol.Payloads.EarlyOomPayload.Write(w, "active", null, journal, "read");
        using var doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(30, doc.RootElement.GetProperty("kills_in_log").GetInt32());
        var kills = doc.RootElement.GetProperty("kills");
        Assert.Equal(20, kills.GetArrayLength());
        Assert.Equal(11, kills[0].GetProperty("pid").GetInt32());
        Assert.Equal(30, kills[19].GetProperty("pid").GetInt32());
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
    [InlineData("{\"limit\":2}", 2)]
    [InlineData("{\"limit\":0}", 1)]
    [InlineData("{\"limit\":500}", 5)]
    [InlineData("{\"limit\":null}", 5)]
    [InlineData("{\"limit\":2,\"n\":4}", 2)] // the new name wins
    [InlineData("{\"limit\":null,\"n\":3}", 3)]
    public void Top_processes_clamps_limit_and_its_old_name_n(string args, int expected)
    {
        Assert.Equal(expected, Payload("top_memory_processes", args).GetProperty("processes").GetArrayLength());
    }

    [Theory]
    [InlineData("{\"n\":\"3\"}")]
    [InlineData("{\"n\":2.5}")]
    [InlineData("{\"n\":true}")]
    [InlineData("{\"n\":[1]}")]
    [InlineData("{\"limit\":\"3\"}", "'limit'")]
    [InlineData("{\"limit\":2.5,\"n\":2}", "'limit'")]
    public void Top_processes_non_integer_limit_is_is_error(string args, string named = "'n'")
    {
        using var doc = _rig.CallTool("top_memory_processes", args);
        var r = doc.RootElement.GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Contains(named, r.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Earlyoom_payload_uses_the_runner_and_vmstat()
    {
        var p = Payload("earlyoom");
        Assert.Equal("active", p.GetProperty("active").GetString());
        Assert.Equal(7, p.GetProperty("kernel_oom_kill_total").GetInt64());
        Assert.Equal("earlyoom: mem avail 5000 MiB\nearlyoom: ok", p.GetProperty("recent_log").GetString());
        Assert.Equal("read", p.GetProperty("journal").GetString());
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
        Assert.Equal(JsonValueKind.Null, p.GetProperty("max_psi_io_full_avg10").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("max_psi_cpu_some_avg10").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("max_server_rss_mib").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("min_disk_avail_pct").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("min_disk_mount").ValueKind);
        Assert.Equal(JsonValueKind.Null, p.GetProperty("min_docker_data_avail_pct").ValueKind);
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
    public void Containers_payload_is_sorted_by_memory_with_daemon_and_nulls()
    {
        var p = Payload("containers", "{\"detail\":true,\"limit\":20}");
        Assert.Equal(2, p.GetProperty("cgroup_version").GetInt32());
        Assert.Equal(11, p.GetProperty("containers_total").GetInt32());
        Assert.Equal(JsonValueKind.Null, p.GetProperty("note").ValueKind);
        var rows = p.GetProperty("containers").EnumerateArray().ToList();
        Assert.Equal(["aaaaaaaaaaaa", "bbbbbbbbbbbb", "build:trq5zxs3kpcbxshcy6ksa5n3m", "docker.service", "888888888888", "docker.service@uid1001", "cccccccccccc", "999999999999", "eeeeeeeeeeee", "build:rootlessbuild0123456789", "containerd.service@uid1001"],
            rows.Select(r => r.GetProperty("id").GetString()));
        var a = rows[0];
        Assert.Equal("container", a.GetProperty("kind").GetString());
        Assert.Equal(1536.0, a.GetProperty("memory_current_mib").GetDouble());
        Assert.Equal(1024.0, a.GetProperty("memory_anon_mib").GetDouble());
        Assert.Equal(512.0, a.GetProperty("memory_file_mib").GetDouble());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("memory_anon_mib").ValueKind);   // no memory.stat
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("memory_file_mib").ValueKind);
        Assert.Equal((2.0, 50, 1.5), (a.GetProperty("cpu_max_cores").GetDouble(), a.GetProperty("cpu_nr_throttled").GetInt32(), a.GetProperty("cpu_throttled_s").GetDouble()));
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("cpu_max_cores").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("cpu_nr_throttled").ValueKind);
        Assert.Equal(2048.0, a.GetProperty("memory_peak_mib").GetDouble());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("memory_max_mib").ValueKind);
        Assert.Equal(9.7, a.GetProperty("memory_pct_of_host").GetDouble());
        Assert.Equal(12.3, a.GetProperty("cpu_usage_s").GetDouble());
        Assert.All(rows, r => Assert.Equal(r.GetProperty("cpu_usage_s").GetRawText(), r.GetProperty("cpu_usage_sec").GetRawText())); // the old name
        Assert.Equal(4.0, a.GetProperty("io_read_mib").GetDouble());
        Assert.Equal(2.0, a.GetProperty("io_write_mib").GetDouble());
        Assert.Equal(1.5, a.GetProperty("psi").GetProperty("cpu").GetProperty("some_avg10").GetDouble());
        Assert.Equal("java", a.GetProperty("main_process").GetString());
        Assert.Equal(1024.0, rows[1].GetProperty("memory_max_mib").GetDouble());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("memory_peak_mib").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("psi").GetProperty("cpu").ValueKind);
        Assert.Equal("build", rows[2].GetProperty("kind").GetString());
        Assert.Equal("docker", rows[2].GetProperty("runtime").GetString());
        Assert.Equal(0.0, rows[2].GetProperty("io_read_mib").GetDouble());
        Assert.Equal(0.0, rows[2].GetProperty("io_write_mib").GetDouble());
        Assert.Equal("cc1", rows[2].GetProperty("main_process").GetString());
        Assert.Equal("daemon", rows[3].GetProperty("kind").GetString());
    }

    [Theory]
    [InlineData("{\"limit\":2}", 2)]
    [InlineData("{\"limit\":0}", 1)]
    [InlineData("{\"limit\":-4}", 1)]
    [InlineData("{\"limit\":500}", 11)]
    [InlineData("{\"limit\":null}", 10)]
    [InlineData("{}", 10)]
    public void Containers_limit_defaults_and_clamps_but_keeps_the_total(string args, int expected)
    {
        var p = Payload("containers", args);
        Assert.Equal(expected, p.GetProperty("containers").GetArrayLength());
        Assert.Equal(11, p.GetProperty("containers_total").GetInt32());
    }

    [Fact]
    public void Containers_limit_keeps_the_largest_rows()
    {
        var ids = Payload("containers", "{\"limit\":2}").GetProperty("containers").EnumerateArray()
            .Select(r => r.GetProperty("id").GetString());
        Assert.Equal(["aaaaaaaaaaaa", "bbbbbbbbbbbb"], ids);
    }

    [Theory]
    [InlineData("{\"limit\":\"3\"}")]
    [InlineData("{\"limit\":2.5}")]
    [InlineData("{\"limit\":true}")]
    public void Containers_non_integer_limit_is_is_error(string args)
    {
        using var doc = _rig.CallTool("containers", args);
        var r = doc.RootElement.GetProperty("result");
        Assert.True(r.GetProperty("isError").GetBoolean());
        Assert.Contains("'limit'", r.GetProperty("content")[0].GetProperty("text").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Containers_on_cgroup_v1_is_empty_with_a_note()
    {
        var empty = Path.Combine(Path.GetTempPath(), "sysmon-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var result = new ContainersTool(new MetricsReader(new ProcFs(empty)), null, TimeProvider.System).Run(null);
            using var d = JsonDocument.Parse(JsonOut.Write(Assert.IsType<ToolOk>(result).Write));
            Assert.Equal(0, d.RootElement.GetProperty("containers_total").GetInt32());
            Assert.Equal(0, d.RootElement.GetProperty("containers").GetArrayLength());
            Assert.Contains("v1", d.RootElement.GetProperty("note").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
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
            ["health", "memory", "pressure", "zram", "load", "top_memory_processes", "earlyoom", "peaks", "disk", "containers", "events", "describe"],
            _rig.Registry.Tools.Select(t => t.Name));
        Assert.Equal(ToolRegistry.Names, _rig.Registry.Tools.Select(t => t.Name)); // what SYSMON_TOOLS accepts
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
