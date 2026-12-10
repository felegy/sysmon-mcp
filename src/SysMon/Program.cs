using System.Reflection;

namespace SysMon;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--version")
        {
            var info = typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
            Console.Out.WriteLine($"sysmon-mcp {info}");
            return 0;
        }

        if (args.Length == 1 && args[0] == "--check")
        {
            // Only this one variable is read; the environment is never enumerated.
            return CheckCommand.Run("/", Environment.GetEnvironmentVariable("SYSMON_THRESHOLDS"),
                Console.Out, Console.Error);
        }

        Console.Error.WriteLine("not implemented yet");
        return 2;
    }
}
