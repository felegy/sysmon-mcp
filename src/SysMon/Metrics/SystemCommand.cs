using System.Diagnostics;

namespace SysMon.Metrics;

/// <summary>
/// How child programs are started. A bare name is looked up in fixed system directories only: .NET itself would also search
/// the current directory before PATH, and over stdio that is the project the client has open, so a file named
/// <c>journalctl</c> in a repository would run. For the same reason the children work in <c>/</c>.
/// </summary>
public static class SystemCommand
{
    /// <summary>The last one is where NixOS keeps its system programs.</summary>
    internal static readonly string[] Directories = ["/usr/bin", "/bin", "/run/current-system/sw/bin"];

    /// <summary>The start info with redirected output and a scrubbed environment. Throws when the program is not there.</summary>
    public static ProcessStartInfo StartInfo(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(Resolve(file))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = "/",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        CommandRunner.ScrubEnvironment(psi.Environment);
        return psi;
    }

    /// <summary>The absolute path of a program; an absolute path is returned as it is.</summary>
    internal static string Resolve(string file)
    {
        if (Path.IsPathRooted(file)) return file;
        if (file.Contains('/')) throw new ArgumentException("a program is a bare name or an absolute path", nameof(file));
        foreach (var dir in Directories)
        {
            var path = Path.Combine(dir, file);
            if (File.Exists(path)) return path;
        }

        // EarlyOomReader tells a missing journalctl from other failures by this text.
        throw new FileNotFoundException($"{file}: No such file or directory");
    }
}
