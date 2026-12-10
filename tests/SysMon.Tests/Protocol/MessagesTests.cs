using System.Text;
using System.Text.Json;
using SysMon.Monitor;
using SysMon.Protocol;

namespace SysMon.Tests.Protocol;

public sealed class MessagesTests
{
    private const string Key = "io.modelcontextprotocol/subscriptionId";

    private static byte[] Id(string raw) => Encoding.UTF8.GetBytes(raw);

    [Fact]
    public void ListenAck_has_the_honored_subset_and_the_subscription_id()
    {
        var bytes = Messages.ListenAck(Id("\"abc\""), ["sysmon://health"]);
        using var d = JsonDocument.Parse(bytes);
        var root = d.RootElement;
        Assert.Equal("2.0", root.GetProperty("jsonrpc").GetString());
        Assert.False(root.TryGetProperty("id", out _));
        Assert.Equal("notifications/subscriptions/acknowledged", root.GetProperty("method").GetString());
        Assert.Equal("abc", root.GetProperty("params").GetProperty("_meta").GetProperty(Key).GetString());
        Assert.Equal(["sysmon://health"],
            root.GetProperty("params").GetProperty("notifications").GetProperty("resourceSubscriptions").EnumerateArray().Select(e => e.GetString()!));
    }

    [Fact]
    public void ListenAck_with_nothing_honored_has_an_empty_array()
    {
        using var d = JsonDocument.Parse(Messages.ListenAck(Id("5"), []));
        Assert.Equal(0, d.RootElement.GetProperty("params").GetProperty("notifications").GetProperty("resourceSubscriptions").GetArrayLength());
    }

    [Fact]
    public void ResourceUpdated_has_uri_and_subscription_id()
    {
        using var d = JsonDocument.Parse(Messages.ResourceUpdated(Id("12"), "sysmon://health"));
        var root = d.RootElement;
        Assert.Equal("notifications/resources/updated", root.GetProperty("method").GetString());
        Assert.Equal("sysmon://health", root.GetProperty("params").GetProperty("uri").GetString());
        Assert.Equal(12, root.GetProperty("params").GetProperty("_meta").GetProperty(Key).GetInt32());
        Assert.False(root.TryGetProperty("id", out _));
    }

    [Fact]
    public void ListenComplete_is_a_response_with_the_same_id_and_complete_result()
    {
        using var d = JsonDocument.Parse(Messages.ListenComplete(Id("\"L-1\"")));
        var root = d.RootElement;
        Assert.Equal("L-1", root.GetProperty("id").GetString());
        Assert.False(root.TryGetProperty("method", out _));
        var result = root.GetProperty("result");
        Assert.Equal("complete", result.GetProperty("resultType").GetString());
        Assert.Equal("L-1", result.GetProperty("_meta").GetProperty(Key).GetString());
    }

    [Fact]
    public void Raw_ids_are_echoed_byte_for_byte_in_every_message()
    {
        var raw = "\"a\\u00e9\\/b\"";
        foreach (var bytes in new[]
                 {
                     Messages.ListenAck(Id(raw), []),
                     Messages.ResourceUpdated(Id(raw), "sysmon://health"),
                     Messages.ListenComplete(Id(raw)),
                 })
        {
            Assert.Contains(raw, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(HealthStatus.Ok, "info", "ok")]
    [InlineData(HealthStatus.Warn, "warning", "warn")]
    [InlineData(HealthStatus.Critical, "critical", "critical")]
    public void LegacyStatus_is_a_logging_notification(HealthStatus status, string level, string wire)
    {
        using var d = JsonDocument.Parse(Messages.LegacyStatus(status, ["r1", "r2"]));
        var root = d.RootElement;
        Assert.Equal("notifications/message", root.GetProperty("method").GetString());
        Assert.False(root.TryGetProperty("id", out _));
        var p = root.GetProperty("params");
        Assert.Equal(level, p.GetProperty("level").GetString());
        Assert.Equal("sysmon", p.GetProperty("logger").GetString());
        Assert.Equal(wire, p.GetProperty("data").GetProperty("status").GetString());
        Assert.Equal(["r1", "r2"], p.GetProperty("data").GetProperty("reasons").EnumerateArray().Select(e => e.GetString()!));
    }
}
