namespace SysMon.Tests;

internal static class Fixture
{
    public static string Dir { get; } = Path.Combine(AppContext.BaseDirectory, "fixtures");

    public static string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));
}
