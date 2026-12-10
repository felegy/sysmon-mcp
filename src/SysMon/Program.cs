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

        Console.Error.WriteLine("not implemented yet");
        return 2;
    }
}
