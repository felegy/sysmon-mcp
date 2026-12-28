using System.Runtime.InteropServices;
using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

internal sealed class FakeFsStats(Func<string, FsStat?> respond) : IFsStats
{
    public List<string> Calls { get; } = [];

    public FsStat? Stat(string path)
    {
        Calls.Add(path);
        return respond(path);
    }
}

public class MountInfoParserTests
{
    private static IReadOnlyList<MountInfoEntry> Host() =>
        MountInfoParser.Parse(File.ReadAllText(Path.Combine(Fixture.Dir, "root", "proc", "1", "mountinfo")));

    private static IReadOnlyList<MountInfoEntry> Self() =>
        MountInfoParser.Parse(File.ReadAllText(Path.Combine(Fixture.Dir, "root", "proc", "self", "mountinfo")));

    [Fact]
    public void Parses_all_fields()
    {
        var e = Host().Single(x => x.MountPoint == "/oem");
        Assert.Equal(30, e.Id);
        Assert.Equal(24, e.ParentId);
        Assert.Equal("8:2", e.Device);
        Assert.Equal("/", e.Root);
        Assert.Equal("rw,relatime", e.Options);
        Assert.Equal("ext4", e.FsType);
        Assert.Equal("/dev/sda2", e.Source);
        Assert.Equal("rw", e.SuperOptions);
        Assert.True(e.IsReadWrite);
        Assert.False(Host()[0].IsReadWrite);
    }

    [Fact]
    public void Decodes_octal_escapes()
    {
        Assert.Contains(Host(), e => e.MountPoint == "/mnt/My Disk");
        Assert.Equal("a b\tc\nd\\e", MountInfoParser.Unescape(@"a\040b\011c\012d\134e"));
        Assert.Equal("/mnt/é", MountInfoParser.Unescape("/mnt/\\303\\251"));
        Assert.Equal(@"\04", MountInfoParser.Unescape(@"\04"));
        Assert.Equal("/mnt/ü x", MountInfoParser.Unescape("/mnt/ü\\040x"));
    }

    [Fact]
    public void Handles_several_and_no_optional_fields()
    {
        var list = MountInfoParser.Parse(
            "1 0 8:1 / /a rw shared:1 master:2 - ext4 /dev/x rw\n2 0 8:2 / /b rw - xfs /dev/y\n");
        Assert.Equal(2, list.Count);
        Assert.Equal("ext4", list[0].FsType);
        Assert.Equal("xfs", list[1].FsType);
        Assert.Equal("", list[1].SuperOptions);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("1 0 8:1 / /a rw")]
    [InlineData("x 0 8:1 / /a rw - ext4 /dev/x rw")]
    [InlineData("1 0 81 / /a rw - ext4 /dev/x rw")]
    [InlineData("1 0 8:1 / a rw - ext4 /dev/x rw")]
    [InlineData("1 0 8:1 / /a rw - ext4")]
    [InlineData("\0\0\0 ÿ \\")]
    public void Skips_malformed_lines(string line)
    {
        Assert.Empty(MountInfoParser.Parse(line));
        var mixed = MountInfoParser.Parse(line + "\n3 0 8:3 / /ok rw - ext4 /dev/z rw\n" + line);
        Assert.Equal("/ok", Assert.Single(mixed).MountPoint);
    }

    [Fact]
    public void Choose_picks_one_row_per_rw_real_device()
    {
        var c = MountSelector.Choose(Host(), Self());
        // not "/" (ro), cos-state (ro), /mnt/usb (ro), nor proc/sysfs/tmpfs/overlay/cgroup2
        Assert.Equal(["/oem", "/usr/local", "/mnt/My Disk", "/root", "/srv/b"], c.Select(x => x.Entry.MountPoint));
        var local = c[1];
        Assert.True(local.Visible);
        Assert.Equal(4, local.BindMounts);
        Assert.True(local.DockerData);
        Assert.Equal(0, c[0].BindMounts);
        Assert.False(c[0].DockerData);
    }

    [Fact]
    public void Choose_prefers_visible_root_slash_over_shorter_hidden_bind()
    {
        // /home is the shortest mount point of 8:5 but is covered by tmpfs in the service
        var c = MountSelector.Choose(Host(), Self());
        Assert.DoesNotContain(c, x => x.Entry.MountPoint == "/home");
    }

    [Theory]
    [InlineData("30 20 0:50 / /home ro,nosuid - tmpfs tmpfs ro", false)] // ProtectHome=yes: an empty directory over /home
    [InlineData("30 20 8:9 / /home ro,relatime - ext4 /dev/sdb1 rw", true)] // ProtectHome=read-only: the same device, read-only
    public void A_separate_home_is_measured_when_the_unit_only_makes_it_read_only(string ownHome, bool visible)
    {
        const string root = "20 1 8:1 / / rw,relatime - ext4 /dev/sda1 rw\n";
        var host = MountInfoParser.Parse(root + "30 20 8:9 / /home rw,relatime - ext4 /dev/sdb1 rw\n");
        var own = MountInfoParser.Parse(root + ownHome + "\n");
        Assert.Equal(visible, MountSelector.Choose(host, own).Single(x => x.Entry.MountPoint == "/home").Visible);
    }

    [Fact]
    public void A_choice_names_every_mount_point_of_its_device()
    {
        // On Kairos one disk is mounted at /usr/local, /home and /var/lib/docker: any of them says what it is used for.
        var host = MountInfoParser.Parse("1 0 8:1 / /mnt/data rw - ext4 /dev/a rw\n2 0 8:1 /h /home rw - ext4 /dev/a rw\n3 0 8:2 / /mnt/backup rw - ext4 /dev/b rw\n");
        var c = MountSelector.Choose(host, null);
        Assert.Equal(["/mnt/data", "/home"], c[0].MountPoints);
        Assert.Equal([true, false], c.Select(x => x.MountPoints.Any(MountPatterns.Critical.Matches)));
    }

    [Fact]
    public void Choose_reports_a_fully_hidden_device_once_as_invisible()
    {
        var c = MountSelector.Choose(Host(), Self()).Single(x => x.Entry.MountPoint == "/root");
        Assert.False(c.Visible);
        Assert.Equal(0, c.BindMounts);
    }

    [Fact]
    public void Choose_without_root_slash_takes_the_shortest_visible_mount()
    {
        var c = MountSelector.Choose(Host(), Self()).Single(x => x.Entry.Device == "8:8");
        Assert.Equal("/srv/b", c.Entry.MountPoint);
        Assert.Equal(1, c.BindMounts);
        Assert.True(c.Visible);
    }

    [Fact]
    public void Choose_shortest_hidden_and_file_order_ties_and_docker_detection()
    {
        var host = MountInfoParser.Parse(
            "1 0 8:1 /x /bb/cc rw - ext4 /dev/a rw\n2 0 8:1 /y /aa rw - ext4 /dev/a rw\n"
            + "3 0 8:2 /p /dd rw - ext4 /dev/b rw\n4 0 8:2 /q /ee rw - ext4 /dev/b rw\n"
            + "5 0 8:3 /r /var/lib/dockerx rw - ext4 /dev/c rw\n6 0 8:4 /s /var/lib/docker/vol rw - ext4 /dev/d rw\n");
        var c = MountSelector.Choose(host, null);
        Assert.Equal(["/aa", "/dd", "/var/lib/dockerx", "/var/lib/docker/vol"], c.Select(x => x.Entry.MountPoint));
        Assert.Equal([false, false, false, true], c.Select(x => x.DockerData));
        var hidden = MountInfoParser.Parse("9 0 0:1 / / ro - tmpfs t ro\n10 0 0:2 / /aa rw - tmpfs t rw\n11 0 0:2 / /bb rw - tmpfs t rw\n12 0 0:3 / /bb/cc rw - tmpfs t rw\n");
        var h = MountSelector.Choose(host, hidden);
        Assert.All(h, x => Assert.False(x.Visible));
        Assert.Equal("/aa", h[0].Entry.MountPoint);
    }

    [Theory]
    [InlineData("/home", "0:29")]
    [InlineData("/home/x/y", "0:29")]
    [InlineData("/homework", "7:0")]
    [InlineData("/usr/local/bin", "8:5")]
    [InlineData("/var/lib/docker/x", "8:5")]
    [InlineData("/nowhere", "7:0")]
    public void Covering_uses_longest_prefix_at_boundary_and_last_on_tie(string path, string device)
    {
        Assert.Equal(device, MountSelector.Covering(Self(), path)!.Device);
    }

    [Fact]
    public void Covering_is_null_without_mounts()
    {
        Assert.Null(MountSelector.Covering([], "/home"));
    }

    [Fact]
    public void Statvfs_struct_is_112_bytes()
    {
        Assert.Equal(112, Marshal.SizeOf<LinuxFsStats.StatVfs>());
    }

    [Fact]
    public void Real_statvfs_of_root_is_sane()
    {
        var s = new LinuxFsStats().Stat("/");
        Assert.NotNull(s);
        Assert.Null(s.Error);
        Assert.True(s.FragmentSize > 0);
        Assert.True(s.Blocks > 0);
        Assert.True(s.BlocksAvail <= s.Blocks);
    }

    [Fact]
    public void Real_statvfs_reports_errno_name()
    {
        var s = new LinuxFsStats().Stat("/definitely/not/here");
        Assert.Equal("ENOENT", s!.Error);
    }

    [Fact]
    public void Real_statvfs_never_throws_on_odd_input()
    {
        Assert.NotNull(new LinuxFsStats().Stat(""));
    }

    private static DiskReader Reader(IFsStats stats, string? root = null) =>
        new(new ProcFs(root ?? Path.Combine(Fixture.Dir, "root")), stats);

    private static FsStat Big(string _) => new(4096, 1000, 250, 5000, 4000);

    [Fact]
    public void Reader_reports_real_writable_mounts_sorted_and_hides_overmounted()
    {
        var fake = new FakeFsStats(Big);
        var mounts = Reader(fake).Read();
        Assert.Equal(["/mnt/My Disk", "/oem", "/root", "/srv/b", "/usr/local"], mounts.Select(m => m.MountPoint));

        var root = mounts[2];
        Assert.False(root.Visible);
        Assert.Null(root.SizeBytes);
        Assert.Null(root.AvailPct);
        Assert.Null(root.InodesTotal);
        Assert.DoesNotContain("/root", fake.Calls);
        Assert.DoesNotContain("/home", fake.Calls);

        var local = mounts.Single(m => m.MountPoint == "/usr/local");
        Assert.True(local.Visible);
        Assert.Equal("ext4", local.FsType);
        Assert.Equal(4, local.BindMounts);
        Assert.True(local.DockerData);
        Assert.Equal(1000L * 4096, local.SizeBytes);
        Assert.Equal(250L * 4096, local.AvailBytes);
        Assert.Equal(25.0, local.AvailPct);
        Assert.Equal(5000, local.InodesTotal);
        Assert.Equal(80.0, local.InodesFreePct);
        var oem = mounts.Single(m => m.MountPoint == "/oem");
        Assert.Equal(0, oem.BindMounts);
        Assert.False(oem.DockerData);
    }

    [Fact]
    public void A_disk_can_be_critical_because_of_a_mount_point_that_is_not_shown()
    {
        // The disk that is shown as /usr/local is mounted at /home, /var/lib/docker and /var/log too.
        var critical = MountPatterns.Parse("SYSMON_DISK_CRITICAL", "/var/lib/docker", MountPatterns.None).Value;
        var disks = new DiskReader(new ProcFs(Path.Combine(Fixture.Dir, "root")), new FakeFsStats(Big), critical: critical).Read();
        Assert.Equal(["/usr/local"], disks.Where(d => d.CanBeCritical).Select(d => d.MountPoint));
    }

    [Fact]
    public void Reader_handles_zero_blocks_zero_inodes_and_errors()
    {
        var fake = new FakeFsStats(p => p switch
        {
            "/oem" => new FsStat(4096, 0, 0, 0, 0),
            "/usr/local" => FsStat.Failed("EIO"),
            "/mnt/My Disk" => null,
            _ => Big(p),
        });
        var mounts = Reader(fake).Read();
        var oem = mounts.Single(m => m.MountPoint == "/oem");
        Assert.True(oem.Visible);
        Assert.Null(oem.AvailPct);
        Assert.Null(oem.InodesFreePct);
        Assert.Equal(0, oem.SizeBytes);
        var local = mounts.Single(m => m.MountPoint == "/usr/local");
        Assert.Equal("EIO", local.Error);
        Assert.Null(local.SizeBytes);
        Assert.True(local.Visible);
        Assert.Equal("unavailable", mounts.Single(m => m.MountPoint == "/mnt/My Disk").Error);
    }

    [Fact]
    public void Reader_falls_back_to_self_mountinfo_and_is_empty_without_any()
    {
        var root = Path.Combine(Path.GetTempPath(), "sysmon-disk-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "proc", "self"));
            Assert.Empty(Reader(new FakeFsStats(Big), root).Read());
            File.WriteAllText(Path.Combine(root, "proc", "self", "mountinfo"),
                "1 0 8:1 / / rw - ext4 /dev/a rw\n2 1 8:1 / /data rw - ext4 /dev/a rw\n");
            var m = Assert.Single(Reader(new FakeFsStats(Big), root).Read());
            Assert.Equal("/", m.MountPoint);
            Assert.True(m.Visible);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
