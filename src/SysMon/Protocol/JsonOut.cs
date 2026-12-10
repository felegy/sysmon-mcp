using System.Buffers;
using System.Text.Json;

namespace SysMon.Protocol;

public static class JsonOut
{
    /// <summary>Runs <paramref name="body"/> against a compact Utf8JsonWriter and returns the bytes.</summary>
    public static byte[] Write(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            body(writer);
        }
        return buffer.WrittenSpan.ToArray();
    }
}
