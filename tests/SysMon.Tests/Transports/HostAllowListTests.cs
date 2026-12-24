using System.Net;
using SysMon.Hosting;
using SysMon.Transports.Http;

namespace SysMon.Tests.Transports;

public class HostAllowListTests
{
    private static ListenAddress.Tcp Tcp(string ip) => new(IPAddress.Parse(ip), 8765);

    [Theory]
    [InlineData("localhost", true)]
    [InlineData("LocalHost:8765", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("127.0.0.1:1", true)] // the port may differ (published or bridged)
    [InlineData("[::1]", true)]
    [InlineData("[::1]:8765", true)]
    [InlineData("[0:0:0:0:0:0:0:1]:8765", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("evil.example", false)]
    [InlineData("evil.example:8765", false)]
    [InlineData("localhost.evil.example", false)]
    [InlineData("127.0.0.1.evil.example", false)]
    [InlineData("localhost, evil.example", false)] // a repeated header
    [InlineData("evil.example, localhost", false)]
    [InlineData("localhost:80@evil.example", false)]
    [InlineData("localhost:8765x", false)]
    [InlineData("[::1]evil", false)]
    [InlineData("[::1", false)]
    [InlineData("::1", false)]
    [InlineData("192.168.1.5", false)]
    public void Loopback_bind(string? host, bool allowed) =>
        Assert.Equal(allowed, new HostAllowList(Tcp("127.0.0.1")).Allows(host));

    [Theory]
    [InlineData("192.168.1.5", "192.168.1.5:8765", true)]
    [InlineData("192.168.1.5", "localhost", true)]
    [InlineData("192.168.1.5", "192.168.1.6", false)]
    [InlineData("fd00::5", "[fd00:0::5]:8765", true)]
    [InlineData("0.0.0.0", "localhost:8765", true)]
    [InlineData("0.0.0.0", "0.0.0.0:8765", false)] // browsers can reach it, so it is not implied by a wildcard bind
    [InlineData("::", "[::]", false)]
    [InlineData("0.0.0.0", "192.168.1.5", false)]
    public void The_bound_address_is_allowed_unless_it_is_a_wildcard(string bind, string host, bool allowed) =>
        Assert.Equal(allowed, new HostAllowList(Tcp(bind)).Allows(host));

    [Fact]
    public void Configured_hosts_are_added_to_the_defaults()
    {
        var (hosts, errors) = HostAllowList.Parse(" host.docker.internal, [fd00::1],fd00:0::2 ,10.0.0.7,");
        Assert.Empty(errors);
        var list = new HostAllowList(Tcp("0.0.0.0"), hosts);
        foreach (var h in new[] { "Host.Docker.Internal:8765", "[fd00::1]", "[fd00::2]:1", "10.0.0.7", "localhost" }) Assert.True(list.Allows(h), h);
        Assert.False(list.Allows("evil.example"));
    }

    [Fact]
    public void A_unix_socket_is_only_checked_when_hosts_are_configured()
    {
        var unix = new ListenAddress.Unix("/run/s.sock");
        Assert.True(new HostAllowList(unix).Allows(null));
        Assert.True(new HostAllowList(unix, []).Allows("anything"));
        var bridged = new HostAllowList(unix, ["localhost"]);
        Assert.True(bridged.Allows("127.0.0.1:8765"));
        Assert.False(bridged.Allows("evil.example:8765"));
        Assert.False(bridged.Allows(null));
    }

    [Theory]
    [InlineData("*")]
    [InlineData("*.example")]
    [InlineData("host:8765")]
    [InlineData("[::1]:8765")]
    [InlineData("http://host")]
    [InlineData("a b")]
    public void Bad_entries_are_errors(string entry)
    {
        var (hosts, errors) = HostAllowList.Parse("ok," + entry);
        Assert.Equal(["ok"], hosts);
        Assert.Contains($"'{entry}'", Assert.Single(errors));
    }
}
