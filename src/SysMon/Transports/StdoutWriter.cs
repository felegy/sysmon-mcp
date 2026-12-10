namespace SysMon.Transports;

/// <summary>
/// The single writer of the stdout channel: one message plus "\n" per call, flushed, under one lock so that
/// concurrent replies and pushes never interleave within a line.
/// </summary>
public sealed class StdoutWriter(Stream stdout) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task WriteAsync(byte[] json, CancellationToken ct = default)
    {
        var line = new byte[json.Length + 1];
        json.CopyTo(line, 0);
        line[^1] = (byte)'\n';

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await stdout.WriteAsync(line, ct).ConfigureAwait(false);
            await stdout.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
