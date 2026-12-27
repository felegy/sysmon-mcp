using SysMon.Protocol;

namespace SysMon.Events;

/// <summary>
/// A bounded history of <see cref="SysEvent"/>s, optionally persisted as JSON Lines (<c>events.jsonl</c>, one event per
/// line) in a state directory so it survives service restarts and reboots.
/// <list type="bullet">
/// <item>Retention: events older than <see cref="Retention"/> (48 h, so at least 24 h is always kept) are dropped.</item>
/// <item>Size: the kept lines never exceed <see cref="MaxBytes"/> (1 MiB). When the file grows past it, the oldest events
/// are dropped down to 75 % of it and the file is rewritten (temp file, then an atomic rename). Expired events are also
/// removed from the file by a rewrite at most once per <see cref="CompactEvery"/>.</item>
/// <item>Rate limit: at most <see cref="MaxPerMinute"/> events per minute; the excess is counted and reported as
/// <see cref="SysEvent.Dropped"/> of the next accepted event, so a flapping status cannot fill the disk.</item>
/// <item>Durability: every event is appended and flushed to the OS (the file is closed after each write); there is no
/// fsync per line, so a power loss can lose the last few seconds of events, never corrupt the earlier ones (a torn last
/// line is skipped on load).</item>
/// <item>Permissions: the file and its compaction temp file are created with mode 0600 whatever the umask; an existing file
/// that is wider is tightened to 0600 when opened (best effort, one warning if it fails).</item>
/// <item>A failed write (a full disk) keeps the events in memory; the first event at least <see cref="RetryEvery"/> later
/// rewrites the file from memory, so nothing within the bounds is lost once there is space again.</item>
/// <item>Without a usable directory the events live in memory only, with the same bounds (<see cref="Persistent"/> is false).</item>
/// </list>
/// Thread-safe (monitor thread, journal follower thread and tool calls). Never throws.
/// </summary>
public sealed class EventStore
{
    public const string FileName = "events.jsonl";
    public const int MaxPerMinute = 60;
    public static readonly TimeSpan DefaultRetention = TimeSpan.FromHours(48);
    /// <summary>How long after a failed write the next event tries the file again.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan CompactEvery = TimeSpan.FromHours(1);
    public const long DefaultMaxBytes = 1024 * 1024;

    private readonly Lock _gate = new();
    private readonly Lock _rateGate = new();
    private readonly TimeProvider _time;
    private readonly Action<string, string>? _warn;
    private readonly string? _path;
    private readonly List<(SysEvent Event, int Bytes)> _events = [];
    private readonly Queue<DateTimeOffset> _stamps = new();
    private long _bytes;        // the kept lines
    private long _fileBytes;    // what the file holds (kept lines plus expired ones not yet compacted)
    private DateTimeOffset _lastCompact;
    private int _pendingDropped;
    private bool _writable;
    private bool _writeWarned;
    private DateTimeOffset? _retryAt; // set only after a failed append: then memory holds the whole history
    private bool _modeWarned;

    public TimeSpan Retention { get; }

    public long MaxBytes { get; }

    /// <summary>True while events are being written to the state directory.</summary>
    public bool Persistent
    {
        get { lock (_gate) return _writable; }
    }

    /// <param name="directory">The state directory, or null for memory only.</param>
    /// <param name="warn">Receives (message, detail); called at most once for an unusable directory and once for a failed write.</param>
    public EventStore(string? directory, TimeProvider time, Action<string, string>? warn = null,
        TimeSpan? retention = null, long maxBytes = DefaultMaxBytes)
    {
        _time = time;
        _warn = warn;
        Retention = retention ?? DefaultRetention;
        MaxBytes = Math.Max(1024, maxBytes);
        _lastCompact = time.GetUtcNow();

        if (string.IsNullOrEmpty(directory)) return;
        try
        {
            if (!Directory.Exists(directory))
            {
                Warn("state directory is not a directory, events are kept in memory only", directory);
                return;
            }

            _path = Path.Combine(directory, FileName);
            Load();
            // Writable? Opening for append creates the file when it is missing.
            using (OpenAppend(_path)) { }
            _writable = true;
            Secure(_path);
            if (_fileBytes != _bytes) Compact(trim: false);
        }
        catch (Exception e)
        {
            _writable = false;
            Warn("state directory is not writable, events are kept in memory only", $"{directory}: {e.Message}");
        }
    }

    /// <summary>The dropped count of retained events plus the pending one: how many events the rate limit has discarded.</summary>
    public long DroppedTotal
    {
        get
        {
            long sum;
            lock (_gate) sum = _events.Sum(e => (long)e.Event.Dropped);
            lock (_rateGate) return sum + _pendingDropped;
        }
    }

    /// <summary>
    /// Records an event unless the rate limit is exhausted (then it only counts the drop and <paramref name="build"/> is not
    /// called). <paramref name="build"/> runs outside any lock, so it may scan /proc.
    /// </summary>
    /// <param name="onError">Receives the exception that lost the event; it must not throw.</param>
    public bool Record(Func<SysEvent> build, Action<Exception>? onError = null)
    {
        int dropped;
        lock (_rateGate)
        {
            var now = _time.GetUtcNow();
            while (_stamps.Count > 0 && (now < _stamps.Peek() || now - _stamps.Peek() >= TimeSpan.FromMinutes(1))) _stamps.Dequeue();
            if (_stamps.Count >= MaxPerMinute)
            {
                _pendingDropped++;
                return false;
            }

            _stamps.Enqueue(now);
            dropped = _pendingDropped;
            _pendingDropped = 0;
        }

        try
        {
            Append(build() with { Dropped = dropped });
            return true;
        }
        catch (Exception e)
        {
            lock (_rateGate) _pendingDropped += dropped;
            onError?.Invoke(e);
            return false;
        }
    }

    /// <summary>
    /// True if a kill event with this pid and journal timestamp is already kept (a restart replays a fresh kill). When
    /// SIGKILL followed the stored SIGTERM, the event takes the new signal and the file is rewritten.
    /// </summary>
    public bool UpdateKill(int pid, string? at, string signal)
    {
        if (at is null) return false;
        lock (_gate)
        {
            var i = _events.FindLastIndex(e => e.Event.Kill is { } k && k.Pid == pid && k.At == at);
            if (i < 0) return false;
            var (e, bytes) = _events[i];
            if (e.Kill!.Signal == signal || e.Kill.Signal == "SIGKILL") return true;

            var updated = e with { Kill = e.Kill with { Signal = signal } };
            var size = JsonOut.Write(w => EventJson.Write(w, updated)).Length + 1;
            _events[i] = (updated, size);
            _bytes += size - bytes;
            Compact(trim: false);
            return true;
        }
    }

    /// <summary>
    /// Events within <paramref name="window"/> of now, newest first. <paramref name="kind"/> is "status", "kill", "service" or null for all.
    /// </summary>
    public IReadOnlyList<SysEvent> Query(TimeSpan window, string? kind, int limit)
    {
        var from = _time.GetUtcNow() - (window > Retention ? Retention : window);
        var result = new List<SysEvent>();
        lock (_gate)
        {
            for (var i = _events.Count - 1; i >= 0 && result.Count < limit; i--)
            {
                var e = _events[i].Event;
                if (e.At < from || (kind is not null && e.Kind != kind)) continue;
                result.Add(e);
            }
        }

        return result;
    }

    public int Count
    {
        get { lock (_gate) return _events.Count; }
    }

    private void Append(SysEvent e)
    {
        var line = JsonOut.Write(w => EventJson.Write(w, e));
        var bytes = line.Length + 1;
        lock (_gate)
        {
            _events.Add((e, bytes));
            _bytes += bytes;
            _fileBytes += bytes;

            if (_writable && _path is not null)
            {
                try
                {
                    using var fs = OpenAppend(_path);
                    fs.Write(line);
                    fs.WriteByte((byte)'\n');
                    fs.Flush();
                }
                catch (Exception ex)
                {
                    _writable = false;
                    _retryAt = _time.GetUtcNow() + RetryEvery;
                    if (!_writeWarned) Warn("writing the event file failed, events are kept in memory only until it works again", ex.Message);
                    _writeWarned = true;
                }
            }

            var now = _time.GetUtcNow();
            if (_retryAt is { } retry && (now >= retry || now < retry - RetryEvery))
            {
                _writable = true; // Compact writes the whole kept history, including the events the file missed
                if (Compact(trim: _bytes > MaxBytes))
                {
                    _retryAt = null;
                    _writeWarned = false; // a later failure is news again
                }
                else
                {
                    _writable = false;
                    _retryAt = now + RetryEvery;
                }

                return;
            }

            if (_fileBytes > MaxBytes || _bytes > MaxBytes) Compact(trim: true);
            else if (now - _lastCompact >= CompactEvery || now < _lastCompact)
            {
                if (_events.Count > 0 && now - _events[0].Event.At > Retention) Compact(trim: false);
                else _lastCompact = now;
            }
        }
    }

    /// <summary>Drops expired events (and, with <paramref name="trim"/>, the oldest down to 75 % of the cap), then rewrites the file. False when the rewrite failed. Holds <c>_gate</c>.</summary>
    private bool Compact(bool trim)
    {
        var now = _time.GetUtcNow();
        var drop = 0;
        while (drop < _events.Count && now - _events[drop].Event.At > Retention) _bytes -= _events[drop++].Bytes;
        if (trim)
            while (drop < _events.Count - 1 && _bytes > MaxBytes * 3 / 4) _bytes -= _events[drop++].Bytes;
        _events.RemoveRange(0, drop);
        _lastCompact = now;

        if (!_writable || _path is null)
        {
            _fileBytes = _bytes;
            return true;
        }

        var tmp = _path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None, UnixCreateMode = PrivateMode,
            }))
            {
                foreach (var (ev, _) in _events)
                {
                    fs.Write(JsonOut.Write(w => EventJson.Write(w, ev)));
                    fs.WriteByte((byte)'\n');
                }

                fs.Flush(flushToDisk: true);
            }

            Secure(tmp); // an old temp file keeps its mode, and a restrictive umask can only narrow the create mode, never widen

            File.Move(tmp, _path, overwrite: true);
            _fileBytes = _bytes;
            return true;
        }
        catch (Exception ex)
        {
            try { File.Delete(tmp); } catch (Exception) { /* best effort */ }
            if (!_writeWarned) Warn("compacting the event file failed", ex.Message);
            _writeWarned = true;
            return false;
        }
    }

    /// <summary>Reads the file into memory: at most the last 2 x cap bytes, malformed and expired lines skipped.</summary>
    private void Load()
    {
        if (_path is null || !File.Exists(_path)) return;
        byte[] data;
        var skipFirst = false;
        using (var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            _fileBytes = fs.Length;
            var take = Math.Min(fs.Length, MaxBytes * 2);
            if (take < fs.Length)
            {
                fs.Seek(fs.Length - take, SeekOrigin.Begin);
                skipFirst = true; // starts in the middle of a line
            }

            data = new byte[take];
            fs.ReadExactly(data);
        }

        var now = _time.GetUtcNow();
        var start = 0;
        var loaded = new List<(SysEvent, int)>();
        while (start < data.Length)
        {
            var end = Array.IndexOf(data, (byte)'\n', start);
            var last = end < 0;
            if (last) end = data.Length;
            var span = data.AsSpan(start, end - start);
            if (!skipFirst && span.Length > 0 && EventJson.TryParse(span) is { } e && now - e.At <= Retention)
                loaded.Add((e, end - start + 1));
            skipFirst = false;
            start = end + 1;
        }

        // Keep chronological order (a file should already have it) and the newest lines that fit the cap.
        loaded.Sort((a, b) => a.Item1.At.CompareTo(b.Item1.At));
        long total = 0;
        var keepFrom = loaded.Count;
        while (keepFrom > 0 && total + loaded[keepFrom - 1].Item2 <= MaxBytes) total += loaded[--keepFrom].Item2;
        foreach (var item in loaded.Skip(keepFrom)) _events.Add((item.Item1, item.Item2));
        _bytes = total;
    }

    /// <summary>Owner read/write only: the history names processes and containers.</summary>
    private const UnixFileMode PrivateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static FileStream OpenAppend(string path) => new(path, new FileStreamOptions
    {
        Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read, UnixCreateMode = PrivateMode,
    });

    /// <summary>Tightens a file that is wider than 0600 (best effort; warns once when that fails).</summary>
    private void Secure(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            if (File.GetUnixFileMode(path) != PrivateMode) File.SetUnixFileMode(path, PrivateMode);
        }
        catch (Exception ex)
        {
            if (!_modeWarned) Warn("could not restrict the event file to its owner (mode 0600)", $"{path}: {ex.Message}");
            _modeWarned = true;
        }
    }

    private void Warn(string message, string detail)
    {
        try
        {
            _warn?.Invoke(message, detail);
        }
        catch (Exception)
        {
            // the sink must not break the store
        }
    }
}
