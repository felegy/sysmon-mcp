using System.Text;

namespace SysMon.Hooks;

/// <summary>
/// A small, forgiving shell lexer for the heavy-command check: it cuts a command line into the simple commands it runs
/// (at <c>; &amp;&amp; || | &amp; newline ( )</c>, <c>$(</c> and backticks, outside quotes) and strips what comes before the
/// program name (<c>VAR=value</c>, <c>sudo</c>, <c>env</c>, <c>time</c>, <c>nice</c>, <c>ionice</c>, <c>timeout</c>, <c>nohup</c>,
/// <c>exec</c>, <c>command</c>, <c>xargs</c>, shell keywords). It is not a shell parser: it never throws and never loops
/// without progress.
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
        ["exec"] = ["-a"],
        ["command"] = [],
        ["xargs"] = ["-a", "-d", "-E", "-e", "-I", "-i", "-L", "-l", "-n", "-P", "-s", "--arg-file", "--delimiter", "--max-args", "--max-procs", "--max-lines", "--max-chars"],
    };

    /// <summary>The commands the line runs, each without its wrappers and assignments (empty ones dropped).</summary>
    public static List<string> Commands(string line) => Commands(line, 0);

    private static List<string> Commands(string line, int depth)
    {
        var result = new List<string>();
        foreach (var segment in Split(line))
        {
            var cmd = Normalize(segment);
            if (cmd.Length == 0) continue;
            result.Add(cmd);
            if (depth < MaxDepth && InnerShellScript(cmd) is { } script) result.AddRange(Commands(script, depth + 1));
        }

        return result;
    }

    private static List<string> Split(string s)
    {
        var segments = new List<string>();
        var sb = new StringBuilder();
        var returns = new Stack<bool>(); // per open "(": true when it was "$(" inside double quotes
        char quote = '\0';
        void Cut()
        {
            if (sb.Length > 0) segments.Add(sb.ToString());
            sb.Clear();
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
                sb.Append(c).Append(s[++i]);
                continue;
            }

            if (quote == '"')
            {
                if (c == '"')
                {
                    quote = '\0';
                    sb.Append(c);
                }
                else if (c == '`' || (c == '$' && i + 1 < s.Length && s[i + 1] == '('))
                {
                    // A command substitution runs even inside double quotes.
                    Cut();
                    if (c == '$')
                    {
                        i++;
                        returns.Push(true);
                        quote = '\0';
                    }
                    else
                    {
                        // A backtick inside quotes: treat what follows as unquoted until the closing backtick.
                        returns.Push(true);
                        quote = '`';
                    }
                }
                else
                {
                    sb.Append(c);
                }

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
                case '`':
                    Cut();
                    if (quote == '`')
                    {
                        quote = returns.Count > 0 && returns.Pop() ? '"' : '\0';
                    }
                    else
                    {
                        quote = '`';
                        returns.Push(false);
                    }

                    break;
                case '(':
                    Cut();
                    returns.Push(false);
                    break;
                case ')':
                    Cut();
                    if (returns.Count > 0 && returns.Pop()) quote = '"';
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
        return segments;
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
