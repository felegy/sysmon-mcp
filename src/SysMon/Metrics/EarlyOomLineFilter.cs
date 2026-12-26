using System.Globalization;

namespace SysMon.Metrics;

/// <summary>
/// Cuts the victim's command line out of the earlyoom log. Since 1.8 earlyoom ends a kill line with <c>, cmdline "..."</c>, which
/// may hold secrets and, because earlyoom does not escape it, line breaks. journalctl indents the further lines of a syslog
/// message; but earlyoom normally logs to stderr, and there journald makes every line an entry of its own that looks like
/// one of earlyoom's. A quote does not show the end either, as a command line may hold quotes. What limits it is the size:
/// earlyoom keeps at most 255 bytes. So after a kill line, the entries of the same process that would still fit and are at
/// most a second younger are dropped. That can cost a harmless line such as "process 123 exited". Feed the lines in order.
/// </summary>
public sealed class EarlyOomLineFilter
{
    private const string CommandLineKey = "cmdline \"";
    private const int MaxCommandLine = 255;
    private static readonly TimeSpan SameWrite = TimeSpan.FromSeconds(1);

    private bool _inMessage; // further, indented lines belong to a message that is cut or dropped
    private int _left; // how much of the command line may still follow
    private string? _source;
    private DateTime? _at;

    /// <summary>The line without a command line; null when the whole line may be part of one (or is empty).</summary>
    public string? Next(string raw)
    {
        var line = raw.TrimEnd('\r');
        if (line.Length == 0) return null;
        if (line[0] is ' ' or '\t')
        {
            if (!_inMessage) return line;
            _left = 0; // a message with several lines comes from syslog, so the next entry is a message of its own
            return null;
        }

        var start = EarlyOomLogParser.MessageStart(line);
        var source = Source(line, start);
        var at = Time(line);
        var fragment = false;
        if (_left > 0 && source == _source)
        {
            // Characters are never more than bytes, so this errs on the side of dropping. "[12B blob data]" stands for
            // unprintable bytes and may be longer than they are.
            var cost = line.EndsWith("blob data]", StringComparison.Ordinal) ? 1 : line.Length - start + 1;
            fragment = cost <= _left && !(at - _at > SameWrite);
            _left = fragment ? _left - cost : 0;
        }

        var cut = line.IndexOf(CommandLineKey, start, StringComparison.Ordinal);
        if (cut >= 0)
        {
            // Also for a dropped line: if it was a real kill, its command line must not get out.
            _left = Math.Max(_left, MaxCommandLine + 1 - (line.Length - cut - CommandLineKey.Length)); // + 1: the closing quote
            _source = source;
            _at = at;
        }

        _inMessage = fragment || cut >= 0;
        return fragment ? null : cut >= 0 ? line[..cut].TrimEnd(' ', ',') : line;
    }

    // "<host> <unit>[<pid>]: "; empty for a line without the journal prefix.
    private static string Source(string line, int start) => start == 0 ? "" : line[line.IndexOf(' ')..start];

    private static DateTime? Time(string line) =>
        EarlyOomLogParser.TimestampOf(line) is { } t
        && DateTime.TryParseExact(t[..19], "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
}
