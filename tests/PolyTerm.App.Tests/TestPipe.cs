namespace PolyTerm.App.Tests;

internal static class TestPipe
{
    /// <summary>
    /// A pipe name of its own for a test. It's short because .NET makes a socket in the temp directory of it on
    /// macOS, where the whole path can't be longer than 104 bytes.
    /// </summary>
    public static string NewName() => $"pt-{Guid.NewGuid():N}"[..15];
}
