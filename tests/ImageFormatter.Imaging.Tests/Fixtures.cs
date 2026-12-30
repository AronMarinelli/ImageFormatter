namespace ImageFormatter.Imaging.Tests;

internal static class Fixtures
{
    public static FileStream Open(string name) => File.OpenRead(FixturePath(name));

    public static byte[] ReadAllBytes(string name) => File.ReadAllBytes(FixturePath(name));

    private static string FixturePath(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
}
