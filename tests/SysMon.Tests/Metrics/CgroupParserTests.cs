using SysMon.Metrics;

namespace SysMon.Tests.Metrics;

public class CgroupParserTests
{
    [Theory]
    [InlineData("cgroup-docker-v2.txt", "/system.slice/docker-3f4a9c1b7e2d5a6b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b.scope", "3f4a9c1b7e2d")]
    [InlineData("cgroup-docker-v1.txt", "/docker/3f4a9c1b7e2d5a6b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b", "3f4a9c1b7e2d")]
    [InlineData("cgroup-podman.txt", "/user.slice/user-1000.slice/user@1000.service/user.slice/libpod-9a8b7c6d5e4f30211203f4e5d6c7b8a99a8b7c6d5e4f30211203f4e5d6c7b8a9.scope/container", "9a8b7c6d5e4f")]
    [InlineData("cgroup-containerd.txt", "/kubepods.slice/kubepods-burstable.slice/kubepods-burstable-pod1234abcd_5678.slice/cri-containerd-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.scope", "0123456789ab")]
    [InlineData("cgroup-kubepods.txt", "/kubepods/burstable/pod1234abcd-5678/fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210", "fedcba987654")]
    [InlineData("cgroup-user-slice.txt", "/user.slice/user-1000.slice/session-3.scope", null)]
    public void Parses_path_and_container_id(string fixture, string path, string? id)
    {
        var c = CgroupParser.Parse(Fixture.Read(fixture));
        Assert.NotNull(c);
        Assert.Equal(path, c.Path);
        Assert.Equal(id, c.ContainerId);
    }

    [Fact]
    public void Prefers_v2_line_over_first_line()
    {
        var c = CgroupParser.Parse("12:pids:/legacy\n0::/unified/path\n");
        Assert.NotNull(c);
        Assert.Equal("/unified/path", c.Path);
    }

    [Fact]
    public void Uses_first_line_without_v2()
    {
        var c = CgroupParser.Parse("12:pids:/first\n11:memory:/second\n");
        Assert.NotNull(c);
        Assert.Equal("/first", c.Path);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no colons here")]
    public void Malformed_returns_null(string input) => Assert.Null(CgroupParser.Parse(input));

    [Fact]
    public void Short_hex_segment_is_not_a_container()
    {
        var c = CgroupParser.Parse("0::/system.slice/docker-abc123.scope");
        Assert.NotNull(c);
        Assert.Null(c.ContainerId);
    }

    [Theory]
    [InlineData("/system.slice/docker-3f4a9c1b7e2d5a6b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b.scope", "docker")]
    [InlineData("/docker/3f4a9c1b7e2d5a6b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b", "docker")]
    [InlineData("/machine.slice/libpod-9a8b7c6d5e4f30211203f4e5d6c7b8a99a8b7c6d5e4f30211203f4e5d6c7b8a9.scope", "podman")]
    [InlineData("/kubepods.slice/cri-containerd-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.scope", "containerd")]
    [InlineData("/system.slice/crio-0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef.scope", "crio")]
    [InlineData("/kubepods/burstable/pod1/fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210", "kubernetes")]
    public void Identify_reports_the_runtime(string path, string runtime) =>
        Assert.Equal(runtime, CgroupParser.Identify(path)?.Runtime);

    [Fact]
    public void Identify_ignores_non_containers() =>
        Assert.Null(CgroupParser.Identify("/system.slice/docker.service"));

    private const string Hex64 = "3f4a9c1b7e2d5a6b8c0d1e2f3a4b5c6d7e8f9a0b1c2d3e4f5a6b7c8d9e0f1a2b";

    [Theory]
    [InlineData("0::/system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m", "build:trq5zxs3kpcbxshcy6ksa5n3m")]
    [InlineData("0::/system.slice/system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m/sub", "build:trq5zxs3kpcbxshcy6ksa5n3m")]
    [InlineData("0::/system.slice/system.slice:podman:trq5zxs3kpcbxshcy6ksa5n3m", null)]
    [InlineData("0::/system.slice/system.slice:docker:short", null)]
    [InlineData("0::/system.slice/system.slice:docker:TRQ5ZXS3KPCBXSHCY6KSA5N3M", null)]
    [InlineData("0::/system.slice/docker:trq5zxs3kpcbxshcy6ksa5n3m", null)]
    public void Build_step_segment_gives_a_build_id(string line, string? id)
    {
        var c = CgroupParser.Parse(line);
        Assert.NotNull(c);
        Assert.Equal(id, c.ContainerId);
    }

    [Fact]
    public void Last_matching_segment_wins_between_build_and_container()
    {
        var build = "system.slice:docker:trq5zxs3kpcbxshcy6ksa5n3m";
        Assert.Equal("3f4a9c1b7e2d", CgroupParser.Parse($"0::/{build}/docker-{Hex64}.scope")!.ContainerId);
        Assert.Equal("build:trq5zxs3kpcbxshcy6ksa5n3m", CgroupParser.Parse($"0::/docker-{Hex64}.scope/{build}")!.ContainerId);
    }
}
