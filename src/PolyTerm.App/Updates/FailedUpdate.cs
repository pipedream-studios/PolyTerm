namespace PolyTerm.App.Updates;

/// <summary>
/// An update that couldn't be installed after PolyTerm had closed for it. What installs it starts the old version again
/// with <c>--update-failed=</c> and a reason, so that PolyTerm can tell the user.
/// </summary>
internal static class FailedUpdate
{
    private const string Argument = "--update-failed=";

    /// <summary>What to tell the user, or null when PolyTerm was started in any other way.</summary>
    public static string? Message(IEnumerable<string> arguments)
    {
        var reason = arguments.FirstOrDefault(a => a.StartsWith(Argument, StringComparison.Ordinal))?[Argument.Length..];
        return reason switch
        {
            null => null,
            "declined" => "Windows didn't get permission to install it.",
            "in-use" => "Another program, such as a terminal or a file manager, is using PolyTerm's folder. Close it first.",
            // Windows Installer's own numbers, which can be looked up.
            _ when reason.StartsWith("msi-", StringComparison.Ordinal) && int.TryParse(reason[4..], out var code) => code == 1618
                ? "Windows is busy installing something else."
                : $"Windows Installer couldn't install it (error {code}).",
            _ => "It couldn't be put in place.",
        };
    }
}
