using System.Text;
using SysMon.Protocol;

namespace SysMon.Tests.Protocol;

public sealed class JsonRpcTests
{
    private static JsonRpcMessage Parse(string json) => JsonRpc.Parse(Encoding.UTF8.GetBytes(json));

    private static string Id(JsonRpcRequest r) => Encoding.UTF8.GetString(r.RawId);

    [Fact]
    public void Request_with_integer_id_keeps_raw_id_and_params()
    {
        using var msg = Parse("""{"jsonrpc":"2.0","id":42,"method":"tools/list","params":{"a":1}}""");
        var r = Assert.IsType<JsonRpcRequest>(msg);
        Assert.Equal("42", Id(r));
        Assert.Equal("tools/list", r.Method);
        Assert.Equal(1, r.Params!.Value.GetProperty("a").GetInt32());
    }

    [Fact]
    public void Request_with_string_id_keeps_quotes_and_escapes_exactly()
    {
        using var msg = Parse("""{"id":"a\u0041\/b","method":"x"}""");
        var r = Assert.IsType<JsonRpcRequest>(msg);
        Assert.Equal("\"a\\u0041\\/b\"", Id(r));
        Assert.Null(r.Params);
    }

    [Fact]
    public void Negative_and_large_integer_ids_are_kept_verbatim()
    {
        using var a = Parse("""{"id":-7,"method":"x"}""");
        Assert.Equal("-7", Id(Assert.IsType<JsonRpcRequest>(a)));
        using var b = Parse("""{"id":12345678901234567890,"method":"x"}""");
        Assert.Equal("12345678901234567890", Id(Assert.IsType<JsonRpcRequest>(b)));
    }

    [Theory]
    [InlineData("""{"id":null,"method":"x"}""")]
    [InlineData("""{"id":1.5,"method":"x"}""")]
    [InlineData("""{"id":1e3,"method":"x"}""")]
    [InlineData("""{"id":true,"method":"x"}""")]
    [InlineData("""{"id":{},"method":"x"}""")]
    [InlineData("""{"id":[1],"method":"x"}""")]
    public void Bad_id_is_invalid_request(string json)
    {
        using var msg = Parse(json);
        var i = Assert.IsType<JsonRpcInvalid>(msg);
        Assert.Equal(McpErrors.InvalidRequest, i.ErrorCode);
        Assert.Null(i.RawId);
    }

    [Theory]
    [InlineData('"')]
    [InlineData('1')]
    public void An_id_of_more_than_256_bytes_is_refused_and_not_echoed(char quoteOrDigit)
    {
        string Id256(string more) => quoteOrDigit + new string('1', 254) + more + quoteOrDigit;

        using var longest = Parse("{\"id\":" + Id256("") + ",\"method\":\"x\"}");
        Assert.Equal(256, Assert.IsType<JsonRpcRequest>(longest).RawId.Length);

        using var tooLong = Parse("{\"id\":" + Id256("1") + ",\"method\":\"x\"}");
        var i = Assert.IsType<JsonRpcInvalid>(tooLong);
        Assert.Equal(McpErrors.InvalidRequest, i.ErrorCode);
        Assert.Contains("256 bytes", i.Message);
        Assert.Null(i.RawId);
    }

    [Theory]
    [InlineData("""{"id":1}""")]
    [InlineData("""{"id":1,"method":5}""")]
    [InlineData("""{"id":1,"method":null}""")]
    [InlineData("42")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void Missing_or_bad_method_and_non_object_root_are_invalid_request(string json)
    {
        using var msg = Parse(json);
        Assert.Equal(McpErrors.InvalidRequest, Assert.IsType<JsonRpcInvalid>(msg).ErrorCode);
    }

    [Fact]
    public void Array_is_a_batch_and_rejected()
    {
        using var msg = Parse("""[{"id":1,"method":"x"}]""");
        var i = Assert.IsType<JsonRpcInvalid>(msg);
        Assert.Equal(McpErrors.InvalidRequest, i.ErrorCode);
        Assert.Equal("batch requests are not supported", i.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("not json")]
    [InlineData("{\"id\":1,\"method\":\"x\"} trailing")]
    public void Invalid_json_is_a_parse_error(string json)
    {
        using var msg = Parse(json);
        Assert.Equal(McpErrors.ParseError, Assert.IsType<JsonRpcInvalid>(msg).ErrorCode);
    }

    [Theory]
    [InlineData("""{"id":1,"method":"\ud800"}""")]
    [InlineData("""{"method":"\udc00x"}""")]
    public void An_unpaired_surrogate_in_the_method_is_a_parse_error(string json)
    {
        using var msg = Parse(json);
        Assert.Equal(McpErrors.ParseError, Assert.IsType<JsonRpcInvalid>(msg).ErrorCode);
    }

    [Fact]
    public void Invalid_utf8_is_a_parse_error()
    {
        using var msg = JsonRpc.Parse(new byte[] { 0x7B, 0xFF, 0xFE, 0x7D });
        Assert.Equal(McpErrors.ParseError, Assert.IsType<JsonRpcInvalid>(msg).ErrorCode);
    }

    [Theory]
    [InlineData("""{"id":1,"method":"x","params":[]}""")]
    [InlineData("""{"id":1,"method":"x","params":5}""")]
    [InlineData("""{"id":1,"method":"x","params":null}""")]
    public void Non_object_params_are_invalid_params_and_echo_the_id(string json)
    {
        using var msg = Parse(json);
        var i = Assert.IsType<JsonRpcInvalid>(msg);
        Assert.Equal(McpErrors.InvalidParams, i.ErrorCode);
        Assert.Equal("1", Encoding.UTF8.GetString(i.RawId!));
    }

    [Fact]
    public void Message_without_id_is_a_notification()
    {
        using var msg = Parse("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        var n = Assert.IsType<JsonRpcNotification>(msg);
        Assert.Equal("notifications/initialized", n.Method);
    }

    [Theory]
    [InlineData("""{"jsonrpc":"2.0","id":1,"result":{}}""")]
    [InlineData("""{"jsonrpc":"2.0","id":1,"error":{"code":-1,"message":"x"}}""")]
    public void Result_or_error_without_method_is_a_response(string json)
    {
        using var msg = Parse(json);
        Assert.IsType<JsonRpcResponse>(msg);
    }

    [Fact]
    public void Params_stay_readable_until_the_message_is_disposed()
    {
        var msg = Parse("""{"id":1,"method":"x","params":{"k":"v"}}""");
        var r = Assert.IsType<JsonRpcRequest>(msg);
        Assert.Equal("v", r.Params!.Value.GetProperty("k").GetString());
        msg.Dispose();
        Assert.Throws<ObjectDisposedException>(() => r.Params!.Value.GetProperty("k"));
    }
}
