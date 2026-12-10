using System.Net;
using SysMon.Hosting;

namespace SysMon.Tests.Hosting;

public class ListenAddressTests
{
    [Fact]
    public void Tcp_ipv4()
    {
        var a = Assert.IsType<ListenAddress.Tcp>(ListenAddress.Parse("tcp://127.0.0.1:8765", out var err));
        Assert.Null(err);
        Assert.Equal(IPAddress.Loopback, a.Address);
        Assert.Equal(8765, a.Port);
    }

    [Fact]
    public void Tcp_ipv6()
    {
        var a = Assert.IsType<ListenAddress.Tcp>(ListenAddress.Parse("tcp://[::1]:9000", out _));
        Assert.Equal(IPAddress.IPv6Loopback, a.Address);
        Assert.Equal(9000, a.Port);
        Assert.Equal("tcp://[::1]:9000", a.ToString());
    }

    [Fact]
    public void Localhost_maps_to_ipv4_loopback()
    {
        var a = Assert.IsType<ListenAddress.Tcp>(ListenAddress.Parse("tcp://localhost:1", out _));
        Assert.Equal(IPAddress.Loopback, a.Address);
    }

    [Theory]
    [InlineData("tcp://example.com:80")]
    [InlineData("tcp://127.0.0.1")]
    [InlineData("tcp://127.0.0.1:0")]
    [InlineData("tcp://127.0.0.1:65536")]
    [InlineData("tcp://127.0.0.1:abc")]
    [InlineData("tcp://127.0.0.1:-1")]
    [InlineData("tcp://1:80")]
    [InlineData("tcp://[127.0.0.1]:80")]
    [InlineData("tcp://[::1]")]
    [InlineData("tcp://::1:80")]
    [InlineData("tcp://[fe80::1%eth0]:80")]
    [InlineData("http://127.0.0.1:80")]
    [InlineData("relative/path")]
    [InlineData("unix://relative")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects(string text)
    {
        Assert.Null(ListenAddress.Parse(text, out var err));
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Unix_uri_and_bare_path()
    {
        Assert.Equal("/run/sysmon/sysmon.sock",
            Assert.IsType<ListenAddress.Unix>(ListenAddress.Parse("unix:///run/sysmon/sysmon.sock", out _)).Path);
        Assert.Equal("/tmp/x.sock", Assert.IsType<ListenAddress.Unix>(ListenAddress.Parse("/tmp/x.sock", out _)).Path);
    }

    [Fact]
    public void Unix_path_length_limit_is_107_bytes()
    {
        var ok = "/" + new string('a', 106);
        Assert.NotNull(ListenAddress.Parse(ok, out _));
        Assert.Null(ListenAddress.Parse(ok + "a", out var err));
        Assert.Contains("107", err);
    }
}
