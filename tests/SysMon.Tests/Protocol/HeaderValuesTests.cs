using SysMon.Protocol;

namespace SysMon.Tests.Protocol;

public sealed class HeaderValuesTests
{
    [Fact]
    public void Spec_example_with_non_ascii_text_decodes()
    {
        Assert.Equal("Hello, 世界", HeaderValues.Decode("=?base64?SGVsbG8sIOS4lueVjA==?="));
    }

    [Fact]
    public void Spec_example_with_padding_whitespace_decodes()
    {
        Assert.Equal(" padded ", HeaderValues.Decode("=?base64?IHBhZGRlZCA=?="));
    }

    [Theory]
    [InlineData("=?BASE64?SGVsbG8sIOS4lueVjA==?=")]
    [InlineData("=?Base64?SGVsbG8=?=")]
    [InlineData("=?base64?SGVsbG8=?")]
    [InlineData("?base64?SGVsbG8=?=")]
    public void Uppercase_or_incomplete_markers_are_not_decoded(string raw)
    {
        Assert.Equal(raw, HeaderValues.Decode(raw));
    }

    [Theory]
    [InlineData("=?base64?!!!?=")]
    [InlineData("=?base64?SGVsbG8?=")]
    [InlineData("=?base64?SGVs bG8=?=")]
    [InlineData("=?base64?/w==?=")] // valid base64, invalid UTF-8
    public void Bad_base64_or_bad_utf8_is_null(string raw)
    {
        Assert.Null(HeaderValues.Decode(raw));
    }

    [Theory]
    [InlineData("get_weather")]
    [InlineData("")]
    [InlineData("sysmon://health")]
    [InlineData("=?base64??=x")]
    public void Plain_value_is_returned_unchanged(string raw)
    {
        Assert.Equal(raw, HeaderValues.Decode(raw));
    }

    [Fact]
    public void Empty_sentinel_payload_decodes_to_empty_string()
    {
        Assert.Equal("", HeaderValues.Decode("=?base64??="));
    }
}
