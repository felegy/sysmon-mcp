using System.IO.Pipelines;
using System.Text;
using SysMon.Transports.Http;

namespace SysMon.Tests.Transports;

/// <summary>Reads from a pipe, records what is written to it.</summary>
internal sealed class DuplexStream : Stream
{
    private readonly Pipe _pipe = new();
    private readonly Stream _reader;

    public DuplexStream() => _reader = _pipe.Reader.AsStream();

    public MemoryStream Written { get; } = new();

    public async Task FeedAsync(string text) => await FeedAsync(Encoding.Latin1.GetBytes(text));

    public async Task FeedAsync(byte[] bytes) => await _pipe.Writer.WriteAsync(bytes, TestContext.Current.CancellationToken);

    public void Complete() => _pipe.Writer.Complete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
        await _reader.ReadAsync(buffer, ct);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        Written.Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Flush()
    {
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Delivers each given chunk as exactly one read (reads never merge chunks), then EOF.</summary>
internal sealed class ChunkedStream(params string[] chunks) : Stream
{
    private readonly LinkedList<byte[]> _chunks = new(chunks.Select(c => Encoding.Latin1.GetBytes(c)));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_chunks.Count == 0) return ValueTask.FromResult(0);
        var chunk = _chunks.First!.Value;
        _chunks.RemoveFirst();
        var n = Math.Min(chunk.Length, buffer.Length);
        chunk.AsMemory(0, n).CopyTo(buffer);
        if (n < chunk.Length) _chunks.AddFirst(chunk[n..]); // the rest is the next read
        return ValueTask.FromResult(n);
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
    }

    public override void Flush()
    {
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

public class HttpRequestReaderTests
{
    private static readonly HttpReaderOptions Fast = new(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(300));

    // The default for Read: generous deadlines for tests that are about framing, not timing, so a loaded runner cannot
    // turn them into 408s. Only the tests that wait for a deadline to fire pass Fast, against input that never arrives.
    private static readonly HttpReaderOptions Patient = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

    private static Task<HttpReadResult> Read(Stream s, HttpReaderOptions? o = null) =>
        new HttpRequestReader(s, o ?? Patient).ReadAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task Parses_a_get_with_lowercase_headers_and_a_query()
    {
        var s = new DuplexStream();
        await s.FeedAsync("GET /mcp?x=1 HTTP/1.1\r\nHost: a\r\nAccept:  text/event-stream \r\nX-Y: 1\r\nX-Y: 2\r\n\r\n");
        var r = (await Read(s)).Request!;
        Assert.Equal("GET", r.Method);
        Assert.Equal("/mcp?x=1", r.Target);
        Assert.Equal("/mcp", r.Path);
        Assert.Equal("text/event-stream", r.Header("accept"));
        Assert.Equal("1, 2", r.Header("x-y"));
        Assert.True(r.Body.IsEmpty);
    }

    [Fact]
    public async Task Reads_split_header_and_body_including_a_split_terminator()
    {
        // One chunk per read, in order, no wall-clock gaps: the split points are exact regardless of runner load.
        var s = new ChunkedStream("POST /mcp HTTP/1.1\r\nContent-Length: 5\r\n\r", "\nhe", "llo");
        var r = (await Read(s, Patient)).Request!;
        Assert.Equal("hello", Encoding.UTF8.GetString(r.Body.Span));
    }

    private const string SplitRequest = "POST /mcp HTTP/1.1\r\nHost: a\r\nContent-Length: 5\r\n\r\nhello";

    public static TheoryData<int> SplitPoints()
    {
        var data = new TheoryData<int>();
        for (var i = 1; i < SplitRequest.Length; i++) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(SplitPoints))]
    public async Task Request_split_into_two_reads_at_any_point_is_read(int at)
    {
        var s = new ChunkedStream(SplitRequest[..at], SplitRequest[at..]);
        Assert.Equal("hello", Encoding.UTF8.GetString((await Read(s, Patient)).Request!.Body.Span));
    }

    [Fact]
    public async Task Request_split_into_three_reads_at_any_points_is_read()
    {
        for (var i = 1; i < SplitRequest.Length - 1; i++)
        for (var j = i + 1; j < SplitRequest.Length; j++)
        {
            var s = new ChunkedStream(SplitRequest[..i], SplitRequest[i..j], SplitRequest[j..]);
            var r = (await Read(s, Patient)).Request;
            Assert.True(r is not null, $"split at {i},{j}");
            Assert.Equal("hello", Encoding.UTF8.GetString(r.Body.Span));
        }
    }

    [Fact]
    public async Task Request_delivered_one_byte_per_read_is_read()
    {
        var s = new ChunkedStream(SplitRequest.Select(c => c.ToString()).ToArray());
        Assert.Equal("hello", Encoding.UTF8.GetString((await Read(s, Patient)).Request!.Body.Span));
    }

    [Fact]
    public async Task Body_in_the_same_chunk_as_the_header_is_used()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 3\r\n\r\nabcEXTRA");
        Assert.Equal("abc", Encoding.UTF8.GetString((await Read(s)).Request!.Body.Span));
    }

    [Fact]
    public async Task Header_block_over_16_KiB_is_431()
    {
        var s = new DuplexStream();
        await s.FeedAsync("GET /mcp HTTP/1.1\r\nX: " + new string('a', 17_000) + "\r\n\r\n");
        Assert.Equal(431, (await Read(s)).ErrorStatus);
    }

    [Fact]
    public async Task Header_block_of_exactly_16_KiB_is_accepted_and_one_more_byte_is_not()
    {
        const string prefix = "GET /mcp HTTP/1.1\r\nX: ";
        var fill = 16 * 1024 - prefix.Length - 4;
        var s = new DuplexStream();
        await s.FeedAsync(prefix + new string('a', fill) + "\r\n\r\n");
        Assert.NotNull((await Read(s)).Request);

        var s2 = new DuplexStream();
        await s2.FeedAsync(prefix + new string('a', fill + 1) + "\r\n\r\n");
        Assert.Equal(431, (await Read(s2)).ErrorStatus);
    }

    [Theory]
    [InlineData("GET /mcp HTTP/2\r\n\r\n")]
    [InlineData("GET /mcp\r\n\r\n")]
    [InlineData("GET  /mcp HTTP/1.1\r\n\r\n")]
    [InlineData("get /mcp HTTP/1.1\r\n\r\n")]
    [InlineData("GET /mcp HTTP/1.1\r\nno-colon\r\n\r\n")]
    [InlineData("GET /mcp HTTP/1.1\r\n folded: x\r\n\r\n")]
    [InlineData("GET /mcp HTTP/1.1\r\nbad name: x\r\n\r\n")]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: 1\r\nContent-Length: 1\r\n\r\nx")]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: abc\r\n\r\n")]
    [InlineData("POST /mcp HTTP/1.1\r\nContent-Length: -1\r\n\r\n")]
    public async Task Malformed_requests_are_400(string request)
    {
        var s = new DuplexStream();
        await s.FeedAsync(request);
        Assert.Equal(400, (await Read(s)).ErrorStatus);
    }

    [Fact]
    public async Task Chunked_is_411()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
        Assert.Equal(411, (await Read(s)).ErrorStatus);
    }

    [Fact]
    public async Task Post_without_content_length_is_411()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\n\r\n");
        Assert.Equal(411, (await Read(s)).ErrorStatus);
    }

    [Fact]
    public async Task Content_length_limit_is_one_million()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 1000001\r\n\r\n");
        Assert.Equal(413, (await Read(s)).ErrorStatus);

        var ok = new DuplexStream();
        await ok.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 1000000\r\n\r\n");
        var task = Read(ok, new HttpReaderOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        await ok.FeedAsync(new byte[1_000_000]);
        Assert.Equal(1_000_000, (await task).Request!.Body.Length);
    }

    [Fact]
    public async Task Expect_100_continue_is_answered_only_after_the_length_is_accepted()
    {
        var rejected = new DuplexStream();
        await rejected.FeedAsync("POST /mcp HTTP/1.1\r\nExpect: 100-continue\r\nContent-Length: 2000000\r\n\r\n");
        Assert.Equal(413, (await Read(rejected)).ErrorStatus);
        Assert.Equal(0, rejected.Written.Length);

        var accepted = new DuplexStream();
        await accepted.FeedAsync("POST /mcp HTTP/1.1\r\nExpect: 100-continue\r\nContent-Length: 2\r\n\r\n");
        var task = Read(accepted, new HttpReaderOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5)));
        for (var i = 0; i < 200 && accepted.Written.Length == 0; i++) await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal("HTTP/1.1 100 Continue\r\n\r\n", Encoding.ASCII.GetString(accepted.Written.ToArray()));
        await accepted.FeedAsync("ok");
        Assert.Equal("ok", Encoding.UTF8.GetString((await task).Request!.Body.Span));
    }

    [Fact]
    public async Task Body_over_the_shared_budget_is_503_and_takes_nothing()
    {
        var budget = new ByteBudget(20_000);
        using var held = budget.TryRent(19_900);
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 20000\r\n\r\n");
        var r = await new HttpRequestReader(s, Patient, budget).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(503, r.ErrorStatus);
        Assert.Equal(100, budget.Available);
    }

    [Fact]
    public async Task A_small_body_is_read_although_the_budget_is_exhausted()
    {
        var budget = new ByteBudget(1000);
        using var held = budget.TryRent(1000);
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 5\r\n\r\nhello");
        var r = await new HttpRequestReader(s, Patient, budget).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal("hello", Encoding.UTF8.GetString(r.Request!.Body.Span));
        Assert.Null(r.Lease);
    }

    [Fact]
    public async Task Budget_is_held_by_the_lease_and_returned_on_dispose()
    {
        var budget = new ByteBudget(50_000);
        var hello = "hello" + new string('x', HttpRequestReader.FreeBodyBytes);
        var s = new DuplexStream();
        await s.FeedAsync($"POST /mcp HTTP/1.1\r\nContent-Length: {hello.Length}\r\n\r\n{hello}");
        var r = await new HttpRequestReader(s, Patient, budget).ReadAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(r.Request);
        Assert.Equal(50_000 - hello.Length, budget.Available);
        Assert.Same(r.Lease!.Buffer, System.Runtime.InteropServices.MemoryMarshal.TryGetArray(r.Request.Body, out var seg) ? seg.Array : null);
        Assert.Equal(hello, Encoding.UTF8.GetString(r.Request.Body.Span));
        r.Lease!.Dispose();
        Assert.Equal(50_000, budget.Available);
    }

    [Fact]
    public async Task Budget_is_returned_when_the_body_never_completes()
    {
        var budget = new ByteBudget(20_000);
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 17000\r\n\r\nabc");
        var timedOut = await new HttpRequestReader(s, Fast, budget).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(408, timedOut.ErrorStatus);
        Assert.Equal(20_000, budget.Available);

        var closed = new DuplexStream();
        await closed.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 17000\r\n\r\nabc");
        closed.Complete();
        var eof = await new HttpRequestReader(closed, Patient, budget).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Null(eof.Request);
        Assert.Equal(20_000, budget.Available);
    }

    [Fact]
    public async Task Silent_connection_is_closed_without_an_error_response()
    {
        var r = await Read(new DuplexStream(), Fast);
        Assert.Null(r.Request);
        Assert.Equal(0, r.ErrorStatus);
    }

    [Fact]
    public async Task Partial_header_then_silence_is_408()
    {
        var s = new DuplexStream();
        await s.FeedAsync("GET /mcp HTTP/1.1\r\nHos");
        Assert.Equal(408, (await Read(s, Fast)).ErrorStatus);
    }

    [Fact]
    public async Task Trickling_bytes_cannot_extend_the_header_deadline()
    {
        var s = new DuplexStream();
        var task = Read(s, new HttpReaderOptions(TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(1)));
        var feeder = Task.Run(async () =>
        {
            foreach (var c in "GET /mcp HTTP/1.1\r\nX-Slow: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
            {
                if (task.IsCompleted) break;
                await s.FeedAsync(c.ToString());
                await Task.Delay(30, TestContext.Current.CancellationToken);
            }
        }, TestContext.Current.CancellationToken);
        Assert.Equal(408, (await task).ErrorStatus);
        await feeder.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Body_that_stalls_is_408()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 10\r\n\r\nabc");
        Assert.Equal(408, (await Read(s, Fast)).ErrorStatus);
    }

    [Fact]
    public async Task Client_leaving_mid_body_is_a_silent_close()
    {
        var s = new DuplexStream();
        await s.FeedAsync("POST /mcp HTTP/1.1\r\nContent-Length: 10\r\n\r\nabc");
        s.Complete();
        var r = await Read(s);
        Assert.Null(r.Request);
        Assert.Equal(0, r.ErrorStatus);
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        var s = new DuplexStream();
        var task = new HttpRequestReader(s, new HttpReaderOptions(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)))
            .ReadAsync(cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }
}
