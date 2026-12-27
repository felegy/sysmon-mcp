using System.Text;

namespace SysMon.Hooks;

/// <summary>
/// A small, forgiving shell lexer for the heavy-command check: it cuts a command line into the simple commands it runs
/// (at <c>; &amp;&amp; || | &amp; newline ( )</c>, <c>$(</c> and backticks, outside quotes) and strips what comes before the
/// program name (<c>VAR=value</c>, <c>sudo</c>, <c>env</c>, <c>time</c>, <c>nice</c>, <c>ionice</c>, <c>timeout</c>, <c>nohup</c>,
/// <c>setsid</c>, <c>stdbuf</c>, <c>exec</c>, <c>command</c>, <c>xargs</c>, shell keywords). The body of a here-document is data, not commands, except for the
/// command substitutions in an unquoted one and for a shell that reads it as its script. It is not a shell parser: it never
/// throws and never loops without progress.
/// </summary>
public static class ShellCommandSegments
{
    private const int MaxDepth = 3;

    private static readonly HashSet<string> Keywords = ["if", "then", "else", "elif", "do", "while", "until", "!", "{", "}"];
    private static readonly HashSet<string> Shells = ["sh", "bash", "zsh", "dash", "ash"];

    // Options of each wrapper that consume the next word (when not written as --opt=value or attached).
    private static readonly Dictionary<string, string[]> Wrappers = new(StringComparer.Ordinal)
    {
        ["sudo"] = ["-u", "-g", "-h", "-p", "-C", "-D", "-R", "-T", "-U", "-r", "-t", "--user", "--group", "--host", "--prompt", "--chdir", "--chroot"],
        ["env"] = ["-u", "-C", "-S", "--unset", "--chdir", "--split-string"],
        ["time"] = ["-f", "-o", "--format", "--output"],
        ["nice"] = ["-n", "--adjustment"],
        ["ionice"] = ["-c", "-n", "-p", "-P", "-u", "--class", "--classdata"],
        ["timeout"] = ["-s", "-k", "--signal", "--kill-after"],
        ["nohup"] = [],
        ["setsid"] = [],
        ["stdbuf"] = ["-i", "-o", "-e", "--input", "--output", "--error"],
        ["exec"] = ["-a"],
        ["command"] = [],
        ["xargs"] = ["-a", "-d", "-E", "-I", "-L", "-n", "-P", "-s", "--arg-file", "--delimiter", "--max-args", "--max-procs", "--max-lines", "--max-chars"],
    };

    /// <summary>The commands the line runs, each without its wrappers and assignments (empty ones dropped).</summary>
    public static List<string> Commands(string line) => Commands(line, 0);

    private static List<string> Commands(string line, int depth)
    {
        var result = new List<string>();
        foreach (var segment in Split(line, depth))
        {
            var cmd = Normalize(segment);
            if (cmd.Length == 0) continue;
            result.Add(cmd);
            if (depth < MaxDepth && InnerShellScript(cmd) is { } script) result.AddRange(Commands(script, depth + 1));
        }

        return result;
    }

    /// <summary>The quote state of an unquoted here-document body: only command substitutions count, the text is dropped.</summary>
    private const char HereBody = 'H';

    /// <param name="FirstSegment">The number of segments before its command line: a shell among the later ones may read the body.</param>
    private readonly record struct HereDoc(string Delimiter, bool StripTabs, bool Quoted, int FirstSegment);

    /// <summary>What an open "(" or backtick interrupted: the command text so far and its quote state.</summary>
    private readonly record struct Frame(StringBuilder Text, char Quote, bool IsSubstitution);

    private static List<string> Split(string s, int depth, char initial = '\0')
    {
        var segments = new List<string>();
        var sb = new StringBuilder();
        var frames = new Stack<Frame>();
        var arithmetic = int.MaxValue; // the depth of the innermost "((": there "<<" is a shift
        var hereDocs = new Queue<HereDoc>();
        var quote = initial;
        void Cut()
        {
            if (sb.Length > 0) segments.Add(sb.ToString());
            sb.Clear();
        }

        // A substitution is one part of a word: the command around it goes on after the closing ")" or backtick.
        void Open(char inner, bool substitution)
        {
            if (!substitution) Cut();
            frames.Push(new Frame(sb, quote, substitution));
            sb = new StringBuilder();
            quote = inner;
        }

        void Close()
        {
            Cut();
            if (!frames.TryPop(out var frame)) return;
            (sb, quote) = (frame.Text, frame.Quote);
            if (frame.IsSubstitution && quote != HereBody) sb.Append('$'); // stands for the substituted value
            if (frames.Count < arithmetic) arithmetic = int.MaxValue;
        }

        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (quote == '\'')
            {
                sb.Append(c);
                if (c == '\'') quote = '\0';
                continue;
            }

            if (c == '\\' && i + 1 < s.Length)
            {
                i++;
                if (s[i] == '\r' && i + 1 < s.Length && s[i + 1] == '\n') i++;
                if (s[i] != '\n') sb.Append(c).Append(s[i]); // a backslash at the end of a line joins it with the next one
                continue;
            }

            // A command substitution runs even inside double quotes.
            if (c == '$' && i + 1 < s.Length && s[i + 1] == '(')
            {
                i++;
                Open('\0', substitution: true);
                if (arithmetic == int.MaxValue && i + 1 < s.Length && s[i + 1] == '(') arithmetic = frames.Count;
                continue;
            }

            if (c == '`')
            {
                if (quote == '`') Close();
                else Open('`', substitution: true);
                continue;
            }

            if (quote is '"' or HereBody)
            {
                if (quote == HereBody) continue;
                sb.Append(c);
                if (c == '"') quote = '\0';
                continue;
            }

            switch (c)
            {
                case '\'' or '"' when quote == '\0':
                    quote = c;
                    sb.Append(c);
                    break;
                case '#' when sb.Length == 0 || char.IsWhiteSpace(sb[^1]):
                    while (i + 1 < s.Length && s[i + 1] != '\n') i++;
                    break;
                case '(':
                    // "<(cmd)" and ">(cmd)" are arguments too.
                    Open(quote, substitution: sb.Length > 0 && sb[^1] is '<' or '>');
                    if (arithmetic == int.MaxValue && i + 1 < s.Length && s[i + 1] == '(') arithmetic = frames.Count;
                    break;
                case ')':
                    Close();
                    break;
                case '<' when i + 2 < s.Length && s[i + 1] == '<' && s[i + 2] == '<':
                    sb.Append("<<<");
                    i += 2;
                    break;
                case '<' when arithmetic == int.MaxValue && ReadHereDoc(s, i, sb, segments.Count) is { } here:
                    hereDocs.Enqueue(here.Doc);
                    sb.Append(' ');
                    i = here.End - 1;
                    break;
                case '\n' when hereDocs.Count > 0:
                    Cut();
                    var lineEnd = segments.Count;
                    while (hereDocs.TryDequeue(out var doc))
                    {
                        var (body, next) = ReadBody(s, i + 1, doc);
                        i = next;
                        if (depth >= MaxDepth) continue;
                        // "bash <<EOF" and "cat <<EOF | bash" run the body.
                        var isScript = false;
                        for (var k = doc.FirstSegment; k < lineEnd && !isScript; k++) isScript = IsShellReadingStdin(segments[k]);
                        if (isScript) segments.AddRange(Split(body, depth + 1));
                        else if (!doc.Quoted) segments.AddRange(Split(body, depth + 1, HereBody));
                    }

                    break;
                case ';' or '&' or '|' or '\n' or '\r':
                    Cut();
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        Cut();
        while (frames.TryPop(out var open)) // never closed, or cut off at the length limit
            if (open.Text.Length > 0) segments.Add(open.Text.ToString());
        return segments;
    }

    /// <summary>A shell without a script file or <c>-c</c>, so it runs what it reads.</summary>
    private static bool IsShellReadingStdin(string segment)
    {
        var words = Words(Normalize(segment));
        if (words.Count == 0 || !Shells.Contains(Basename(words[0].Text))) return false;
        for (var i = 1; i < words.Count; i++)
        {
            var w = words[i].Text;
            if (w == "-" || w.TrimStart("0123456789").StartsWith('<') || w.TrimStart("0123456789").StartsWith('>')) return true;
            if (w[0] is not ('-' or '+')) return false;
            if (w.StartsWith("--", StringComparison.Ordinal)) continue;
            if (w.Contains('c')) return false;
            if (w.Contains('s')) return true;
            if (w[^1] is 'o' or 'O') i++; // "-o pipefail"
        }

        return true;
    }

    /// <summary>The here-document operator at <paramref name="at"/> ("&lt;&lt;WORD", "&lt;&lt;-'WORD'") and the index after its word, or null.</summary>
    private static (HereDoc Doc, int End)? ReadHereDoc(string s, int at, StringBuilder command, int firstSegment)
    {
        if (at + 1 >= s.Length || s[at + 1] != '<') return null;
        if (command.ToString().TrimStart().StartsWith("let ", StringComparison.Ordinal)) return null; // "let x=1<<2" is a shift
        var i = at + 2;
        var strip = i < s.Length && s[i] == '-';
        if (strip) i++;
        while (i < s.Length && s[i] is ' ' or '\t') i++;

        var word = new StringBuilder();
        var quoted = false;
        for (; i < s.Length; i++)
        {
            var c = s[i];
            if (c is '\'' or '"')
            {
                var close = s.IndexOf(c, i + 1);
                if (close < 0) return null;
                word.Append(s, i + 1, close - i - 1);
                quoted = true;
                i = close;
            }
            else if (c == '\\' && i + 1 < s.Length)
            {
                word.Append(s[++i]);
                quoted = true;
            }
            else if (char.IsWhiteSpace(c) || c is ';' or '&' or '|' or '<' or '>' or '(' or ')' or '`') break;
            else word.Append(c);
        }

        if (word.Length == 0 && !quoted) return null;
        return (new HereDoc(word.ToString(), strip, quoted, firstSegment), i);
    }

    /// <summary>
    /// The body from <paramref name="start"/> up to the delimiter's line, and the index of the newline that ends that line. Like
    /// in a shell a missing delimiter makes the rest the body (the command may also have been cut to its first 8 KiB).
    /// </summary>
    private static (string Body, int Next) ReadBody(string s, int start, HereDoc doc)
    {
        var line = start;
        while (line < s.Length)
        {
            var end = s.IndexOf('\n', line);
            if (end < 0) end = s.Length;
            var text = s.AsSpan(line, end - line).TrimEnd('\r');
            if (doc.StripTabs) text = text.TrimStart('\t');
            if (text.SequenceEqual(doc.Delimiter)) return (s[start..line], end);
            line = end + 1;
        }

        return (start < s.Length ? s[start..] : "", s.Length);
    }

    /// <summary>Skips assignments, wrappers (with their options) and shell keywords; returns the rest, trimmed.</summary>
    private static string Normalize(string segment)
    {
        var words = Words(segment);
        var i = 0;
        while (i < words.Count)
        {
            var w = words[i].Text;
            if (IsAssignment(w) || Keywords.Contains(w))
            {
                i++;
                continue;
            }

            w = Basename(w);
            if (!Wrappers.TryGetValue(w, out var valueOptions)) break;
            i++;
            while (i < words.Count)
            {
                var o = words[i].Text;
                if (o == "--")
                {
                    i++;
                    break;
                }

                if (o.Length > 1 && o[0] == '-')
                {
                    if (w == "command" && o.AsSpan(1).IndexOfAny('v', 'V') >= 0) return ""; // "command -v x" only looks x up
                    i++;
                    if (Array.IndexOf(valueOptions, o) >= 0) i++;
                    continue;
                }

                if (w == "env" && IsAssignment(o))
                {
                    i++;
                    continue;
                }

                break;
            }

            // The duration of "timeout 30 cmd" and "timeout 1.5m cmd".
            if (w == "timeout" && i < words.Count && IsDuration(words[i].Text)) i++;
        }

        return i >= words.Count ? "" : segment[words[i].Start..].Trim();
    }

    /// <summary>The program word without quotes and directory: <c>"/usr/bin/docker"</c> gives <c>docker</c>.</summary>
    private static string Basename(string word)
    {
        var w = word.Trim('"', '\'');
        var slash = w.LastIndexOf('/');
        return slash >= 0 ? w[(slash + 1)..] : w;
    }

    /// <summary>The command with its first word reduced to the program name (<c>/usr/bin/docker ps</c> gives <c>docker ps</c>).</summary>
    public static string ProgramBasename(string command)
    {
        var words = Words(command);
        if (words.Count == 0) return command;
        var first = words[0];
        return Basename(first.Text) + command[(first.Start + first.Text.Length)..];
    }

    private static bool IsAssignment(string w)
    {
        var eq = w.IndexOf('=');
        if (eq <= 0) return false;
        if (!(char.IsAsciiLetter(w[0]) || w[0] == '_')) return false;
        for (var k = 1; k < eq; k++)
            if (!(char.IsAsciiLetterOrDigit(w[k]) || w[k] == '_')) return false;
        return true;
    }

    private static bool IsDuration(string w) =>
        w.Length > 0 && (char.IsAsciiDigit(w[0]) || w[0] == '.') && w.All(ch => char.IsAsciiDigit(ch) || ch is '.' or 's' or 'm' or 'h' or 'd');

    /// <summary>For <c>bash -c "script"</c> (also <c>-lc</c>): the script text, quotes removed; otherwise null.</summary>
    private static string? InnerShellScript(string cmd)
    {
        var words = Words(cmd);
        if (words.Count < 3) return null;
        var program = words[0].Text;
        var slash = program.LastIndexOf('/');
        if (!Shells.Contains(slash >= 0 ? program[(slash + 1)..] : program)) return null;
        for (var i = 1; i < words.Count - 1; i++)
        {
            var o = words[i].Text;
            if (o.Length < 2 || o[0] != '-' || o[1] == '-') break;
            if (!o.Contains('c')) continue;
            var script = cmd[words[i + 1].Start..].Trim();
            if (script.Length >= 2 && script[0] is '"' or '\'' && script[^1] == script[0]) script = script[1..^1];
            else if (script.Length >= 1 && script[0] is '"' or '\'') script = script[1..];
            return script;
        }

        return null;
    }

    private readonly record struct Word(string Text, int Start);

    /// <summary>Whitespace-separated words, quote aware, with their start offsets.</summary>
    private static List<Word> Words(string s)
    {
        var words = new List<Word>();
        var i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            if (i >= s.Length) break;
            var start = i;
            char quote = '\0';
            for (; i < s.Length; i++)
            {
                var c = s[i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    else if (c == '\\' && quote == '"' && i + 1 < s.Length) i++;
                }
                else if (c == '\\' && i + 1 < s.Length) i++;
                else if (c is '\'' or '"') quote = c;
                else if (char.IsWhiteSpace(c)) break;
            }

            words.Add(new Word(s[start..i], start));
        }

        return words;
    }
}
