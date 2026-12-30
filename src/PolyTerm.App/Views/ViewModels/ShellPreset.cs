using Microsoft.Win32;

namespace PolyTerm.App.ViewModels;

/// <summary>Something a Local Shell connection can start from (issue #868): choosing it fills in the fields, which can then be edited.</summary>
/// <param name="Name">How it's listed.</param>
/// <param name="Program">For "Shell Executable"; empty for the usual shell.</param>
/// <param name="Arguments">For "Arguments". May have <see cref="Server"/> and <see cref="User"/> in it, for the user to replace.</param>
public sealed record ShellPreset(string Name, string Program = "", string Arguments = "")
{
    /// <summary>Stands for the server's name. Not a name a real server is likely to have, as it can't be saved.</summary>
    public const string Server = "your-server";

    /// <summary>Stands for the user's name on the server.</summary>
    public const string User = "your-user";

    public static ShellPreset Usual { get; } = new("Your usual shell");

    public override string ToString() => Name;

    /// <summary>Whether <paramref name="arguments"/> still have a name in them that was to be replaced.</summary>
    public static bool HasPlaceholder(string arguments) =>
        arguments.Contains(Server, StringComparison.Ordinal) || arguments.Contains(User, StringComparison.Ordinal);

    /// <summary>What there is to start from on this computer.</summary>
    public static IReadOnlyList<ShellPreset> Find() => Find(
        OperatingSystem.IsWindows(), File.Exists, Environment.GetEnvironmentVariable("PATH"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), HasWslDistribution());

    internal static IReadOnlyList<ShellPreset> Find(
        bool windows, Func<string, bool> exists, string? path, string home, string programFiles, bool hasWsl)
    {
        // An app opened from the Finder has a PATH without the folders that Homebrew and the like use.
        string[] usualPlaces = windows
            ? [$@"{programFiles}\PowerShell\7\pwsh.exe"]
            : ["/opt/homebrew/bin/pwsh", "/usr/local/bin/pwsh", "/usr/bin/pwsh", "/snap/bin/pwsh",
               "/opt/microsoft/powershell/7/pwsh", $"{home}/.dotnet/tools/pwsh"];
        var pwsh = (path ?? "").Split(windows ? ';' : ':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(folder => windows ? $@"{folder.TrimEnd('\\')}\pwsh.exe" : $"{folder.TrimEnd('/')}/pwsh")
            .Concat(usualPlaces)
            .FirstOrDefault(exists);

        var result = new List<ShellPreset> { Usual };
        if (windows)
        {
            result.Add(new("Remote PowerShell (WinRM)", "powershell.exe",
                $"-NoExit -Command \"Enter-PSSession -ComputerName {Server} -Credential {User}\""));
        }
        else if (pwsh is not null)
        {
            // Needs the PSWSMan module. Its default sign-in asks the system's Kerberos, which fails for a user of the server's own.
            result.Add(new("Remote PowerShell (WinRM)", pwsh,
                $"-NoLogo -NoExit -Command 'Enter-WinRMSession -ComputerName {Server} -Credential {User} " +
                "-SessionOption (New-WinRMSessionOption -AuthProvider Devolutions)'"));
        }

        if (pwsh is not null) result.Add(new("PowerShell 7", pwsh, "-NoLogo"));
        if (windows) result.Add(new("Command Prompt", "cmd.exe"));
        if (windows && hasWsl) result.Add(new("WSL", "wsl.exe"));
        return result;
    }

    /// <summary>Whether WSL has a Linux to open. <c>wsl.exe</c> itself is there without one.</summary>
    private static bool HasWslDistribution()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Lxss");
            return key?.GetValue("DefaultDistribution") is string { Length: > 0 };
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
