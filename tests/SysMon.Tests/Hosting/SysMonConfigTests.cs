using SysMon.Hosting;
using SysMon.Metrics;

namespace SysMon.Tests.Hosting;

public class SysMonConfigTests
{
    private static (SysMonConfig? Config, IReadOnlyList<string> Errors, List<string> Asked) Load(
        string[] args, Dictionary<string, string>? env = null)
    {
        var asked = new List<string>();
        var (c, e) = SysMonConfig.Load(args, name =>
        {
            asked.Add(name);
            return env is not null && env.TryGetValue(name, out var v) ? v : null;
        });
        return (c, e, asked);
    }

    [Fact]
    public void Defaults_are_stdio()
    {
        var (c, e, _) = Load([]);
        Assert.Empty(e);
        Assert.Equal(RunMode.Stdio, c!.Mode);
        Assert.Null(c.Listen);
        Assert.Equal(Convert.ToInt32("660", 8), c.SocketMode);
        Assert.Null(c.Token);
        Assert.Equal(1000, c.IntervalMs);
        Assert.Equal(LogLevel.Info, c.LogLevel);
    }

    [Fact]
    public void Getenv_is_called_only_with_the_known_names()
    {
        var (_, _, asked) = Load(["--http"]);
        Assert.NotEmpty(asked);
        Assert.All(asked, n => Assert.Contains(n, SysMonConfig.EnvNames));
        Assert.Equal(13, SysMonConfig.EnvNames.Length);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData(" , ", null)]
    [InlineData("health, containers,", "health|containers")]
    public void Tools_are_unset_by_default_and_parsed_from_the_list(string? value, string? expected)
    {
        var (c, errors, _) = Load([], value is null ? null : new() { ["SYSMON_TOOLS"] = value });
        Assert.Empty(errors);
        Assert.Equal(expected, c!.Tools is null ? null : string.Join('|', c.Tools));
    }

    [Fact]
    public void An_unknown_tool_is_a_configuration_error()
    {
        var (c, errors, _) = Load([], new() { ["SYSMON_TOOLS"] = "health,container" });
        Assert.Null(c);
        Assert.Contains("'container' is not a tool", Assert.Single(errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Allowed_hosts_are_empty_by_default_and_parsed_from_the_list()
    {
        Assert.Empty(Load([]).Config!.AllowedHosts);
        Assert.Equal(["box.lan", "fd00::1"], Load([], new() { ["SYSMON_ALLOWED_HOSTS"] = "box.lan,[fd00::1]" }).Config!.AllowedHosts);
        var (c, e, _) = Load([], new() { ["SYSMON_ALLOWED_HOSTS"] = "box.lan:8765" });
        Assert.Null(c);
        Assert.Contains("SYSMON_ALLOWED_HOSTS entry 'box.lan:8765'", Assert.Single(e));
    }

    [Fact]
    public void Disk_exclude_unset_is_the_default()
    {
        var (c, e, _) = Load([]);
        Assert.Empty(e);
        Assert.Same(MountPatterns.Excluded, c!.DiskExclude);
        Assert.True(c.DiskExclude.Matches("/oem"));
    }

    [Fact]
    public void Disk_exclude_empty_excludes_nothing_unlike_other_variables()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_DISK_EXCLUDE"] = "" });
        Assert.Empty(e);
        Assert.False(c!.DiskExclude.Matches("/oem"));
        Assert.Empty(c.DiskExclude.Patterns);
    }

    [Fact]
    public void Disk_exclude_list_replaces_the_default_and_ignores_a_trailing_slash()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_DISK_EXCLUDE"] = "/data/, /mnt/x ,/srv/*" });
        Assert.Empty(e);
        Assert.Equal(["/data", "/mnt/x", "/srv/*"], c!.DiskExclude.Patterns);
        Assert.True(c.DiskExclude.Matches("/data"));
        Assert.True(c.DiskExclude.Matches("/data/"));
        Assert.True(c.DiskExclude.Matches("/srv/a"));
        Assert.False(c.DiskExclude.Matches("/srv"));
        Assert.False(c.DiskExclude.Matches("/oem"));
    }

    [Fact]
    public void Disk_exclude_relative_entry_is_a_config_error()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_DISK_EXCLUDE"] = "/oem,boot,/ok" });
        Assert.Null(c);
        Assert.Equal("SYSMON_DISK_EXCLUDE entry 'boot' is not an absolute path", Assert.Single(e));
    }

    [Fact]
    public void Disk_exclude_default_matches_boot_efi_and_below_but_not_lookalikes()
    {
        var d = MountPatterns.Excluded;
        Assert.True(d.Matches("/boot/efi"));
        Assert.True(d.Matches("/boot/efi/sub"));
        Assert.True(d.Matches("/boot"));
        Assert.False(d.Matches("/boot2"));
        Assert.False(d.Matches("/boot/efi2"));
        Assert.False(d.Matches("/oem/x"));
        Assert.False(d.Matches("/oemx"));
    }

    [Fact]
    public void Disk_critical_has_a_default_and_takes_the_same_patterns_as_the_exclusion()
    {
        var d = Load([]).Item1!.DiskCritical!;
        Assert.All(["/", "/home", "/home/clu", "/var/lib/docker", "/usr/local"], m => Assert.True(d.Matches(m)));
        Assert.All(["/mnt/backup", "/media/usb", "/boot", "/homes"], m => Assert.False(d.Matches(m)));

        var (own, _, _) = Load([], new() { ["SYSMON_DISK_CRITICAL"] = "/data,/mnt/*" });
        Assert.Equal(["/data", "/mnt/*"], own!.DiskCritical!.Patterns);
        Assert.Empty(Load([], new() { ["SYSMON_DISK_CRITICAL"] = "" }).Item1!.DiskCritical!.Patterns); // no disk is ever critical
        var (none, errors, _) = Load([], new() { ["SYSMON_DISK_CRITICAL"] = "data" });
        Assert.Null(none);
        Assert.Equal("SYSMON_DISK_CRITICAL entry 'data' is not an absolute path", Assert.Single(errors));
    }

    [Fact]
    public void Http_flag_without_address_uses_default()
    {
        var (c, _, _) = Load(["--http"]);
        Assert.Equal(RunMode.Http, c!.Mode);
        Assert.Equal("tcp://127.0.0.1:8765", c.Listen!.ToString());
    }

    [Fact]
    public void Http_address_overrides_env()
    {
        var (c, _, _) = Load(["--http", "tcp://127.0.0.1:1234"], new() { ["SYSMON_LISTEN"] = "tcp://127.0.0.1:9999" });
        Assert.Equal("tcp://127.0.0.1:1234", c!.Listen!.ToString());
    }

    [Fact]
    public void Env_listen_alone_means_http()
    {
        var (c, _, _) = Load([], new() { ["SYSMON_LISTEN"] = "/tmp/s.sock" });
        Assert.Equal(RunMode.Http, c!.Mode);
        Assert.IsType<ListenAddress.Unix>(c.Listen);
    }

    [Fact]
    public void Env_listen_is_used_with_bare_http_flag()
    {
        var (c, _, _) = Load(["--http"], new() { ["SYSMON_LISTEN"] = "tcp://localhost:5000" });
        Assert.Equal("tcp://127.0.0.1:5000", c!.Listen!.ToString());
    }

    [Fact]
    public void Empty_values_count_as_unset()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_LISTEN"] = "", ["SYSMON_TOKEN"] = "" });
        Assert.Empty(e);
        Assert.Equal(RunMode.Stdio, c!.Mode);
        Assert.Null(c.Token);
    }

    [Theory]
    [InlineData("660", "660")]
    [InlineData("0660", "660")]
    [InlineData("600", "600")]
    [InlineData("0777", "777")]
    public void Socket_mode_octal(string text, string expectedOctal)
    {
        var (c, e, _) = Load([], new() { ["SYSMON_SOCKET_MODE"] = text });
        Assert.Empty(e);
        Assert.Equal(Convert.ToInt32(expectedOctal, 8), c!.SocketMode);
    }

    [Theory]
    [InlineData("rw")]
    [InlineData("689")]
    [InlineData("1777")]
    [InlineData("-1")]
    public void Socket_mode_invalid_is_fatal(string text)
    {
        var (c, e, _) = Load([], new() { ["SYSMON_SOCKET_MODE"] = text });
        Assert.Null(c);
        Assert.Single(e);
    }

    [Theory]
    [InlineData("5", 200)]
    [InlineData("200", 200)]
    [InlineData("1500", 1500)]
    [InlineData("999999", 60000)]
    public void Interval_is_clamped(string text, int expected)
    {
        var (c, _, _) = Load([], new() { ["SYSMON_INTERVAL_MS"] = text });
        Assert.Equal(expected, c!.IntervalMs);
    }

    [Fact]
    public void Interval_non_number_is_fatal()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_INTERVAL_MS"] = "fast" });
        Assert.Null(c);
        Assert.Single(e);
    }

    [Theory]
    [InlineData("debug", LogLevel.Debug)]
    [InlineData("INFO", LogLevel.Info)]
    [InlineData("warn", LogLevel.Warn)]
    [InlineData("error", LogLevel.Error)]
    public void Log_level(string text, LogLevel expected)
    {
        var (c, _, _) = Load([], new() { ["SYSMON_LOG_LEVEL"] = text });
        Assert.Equal(expected, c!.LogLevel);
    }

    [Fact]
    public void Log_level_invalid_is_fatal()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_LOG_LEVEL"] = "chatty" });
        Assert.Null(c);
        Assert.Single(e);
    }

    [Fact]
    public void Threshold_errors_are_warnings()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_THRESHOLDS"] = "ram_warn=abc,ram_crit=5" });
        Assert.Empty(e);
        Assert.NotEmpty(c!.Warnings);
        Assert.Equal(5, c.Thresholds.RamCritPct);
    }

    [Fact]
    public void Bad_listen_and_unknown_argument_are_fatal_and_never_echo_the_token()
    {
        var (c, e, _) = Load(["--bogus", "--http", "tcp://example.com:1"], new() { ["SYSMON_TOKEN"] = "s3cret-token" });
        Assert.Null(c);
        Assert.Equal(2, e.Count);
        Assert.DoesNotContain(e, x => x.Contains("s3cret-token"));
    }

    [Fact]
    public void Token_is_kept()
    {
        var (c, _, _) = Load([], new() { ["SYSMON_TOKEN"] = "abc" });
        Assert.Equal("abc", c!.Token);
    }

    [Fact]
    public void State_dir_is_null_without_either_variable()
    {
        var (c, e, _) = Load([]);
        Assert.Empty(e);
        Assert.Null(c!.StateDir);
    }

    [Fact]
    public void State_dir_comes_from_SYSMON_STATE_DIR()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_STATE_DIR"] = "/var/lib/x" });
        Assert.Empty(e);
        Assert.Equal("/var/lib/x", c!.StateDir);
    }

    [Fact]
    public void STATE_DIRECTORY_from_systemd_wins_and_only_its_first_entry_counts()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_STATE_DIR"] = "/var/lib/x", ["STATE_DIRECTORY"] = "/var/lib/private/sysmon-mcp:/var/lib/other" });
        Assert.Empty(e);
        Assert.Equal("/var/lib/private/sysmon-mcp", c!.StateDir);
    }

    [Fact]
    public void A_relative_SYSMON_STATE_DIR_is_a_configuration_error()
    {
        var (c, e, _) = Load([], new() { ["SYSMON_STATE_DIR"] = "relative/dir" });
        Assert.Null(c);
        Assert.Equal("SYSMON_STATE_DIR 'relative/dir' is not an absolute path", Assert.Single(e));
    }

    [Fact]
    public void A_relative_STATE_DIRECTORY_is_ignored_with_a_warning()
    {
        var (c, e, _) = Load([], new() { ["STATE_DIRECTORY"] = "sysmon-mcp", ["SYSMON_STATE_DIR"] = "/var/lib/x" });
        Assert.Empty(e);
        Assert.Equal("/var/lib/x", c!.StateDir);
        Assert.Contains(c.Warnings, w => w.Contains("STATE_DIRECTORY", StringComparison.Ordinal));
    }
}
