using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PolyTerm.App.Updates;

/// <summary>
/// The PolyTerm that the MSI installed for everyone, when this one is installed for just the current user (issue
/// #717). Neither kind of install replaces the other, so someone who moves to "Just me" has both.
/// </summary>
internal interface IEveryoneCopy
{
    /// <summary>The folder it's in.</summary>
    string Folder { get; }

    /// <summary>This copy's MCP server, for AI tools that were set up with the other one's.</summary>
    string McpServer { get; }

    /// <summary>Whether there is one to remove.</summary>
    bool IsInstalled();

    /// <summary>Uninstalls it, which asks for an administrator. Gives why it couldn't, for the user, or null once it's gone.</summary>
    Task<string?> RemoveAsync();
}

/// <param name="thisFolder">The folder PolyTerm is running from.</param>
/// <param name="everyoneFolder">Where the copy for everyone is.</param>
/// <param name="findProduct">Gives Windows Installer's product code for the copy for everyone, or null when there's none.</param>
/// <param name="running">Gives the paths of the running programs with a name, as <see cref="RunningPrograms.Paths"/> does.</param>
/// <param name="msiexec">Runs Windows Installer with these arguments, and gives its exit code.</param>
internal sealed partial class EveryoneCopy(
    string thisFolder, string everyoneFolder, Func<string?> findProduct, Func<string, IEnumerable<string?>> running,
    Func<string, Task<int>> msiexec) : IEveryoneCopy
{
    /// <summary>From <c>PolyTerm.wxs</c>. It never changes.</summary>
    private const string UpgradeCode = "{013F7F37-CB99-486F-BC4A-6E9BDA564250}";

    public string Folder { get; } = Path.TrimEndingDirectorySeparator(everyoneFolder);

    public string McpServer { get; } = Path.Combine(thisFolder, "mcp", "polyterm-mcp.exe");

    /// <summary>For the PolyTerm in <paramref name="folder"/>. Null unless that's one the MSI installed for just this user.</summary>
    [SupportedOSPlatform("windows")]
    public static EveryoneCopy? For(string folder, string? everyoneFolder, string? userFolder)
    {
        // PolyTerm 1.4 and older left no record of their folder.
        everyoneFolder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PolyTerm");
        return IsSameFolder(folder, userFolder) && !IsSameFolder(folder, everyoneFolder)
            ? new EveryoneCopy(folder, everyoneFolder, FindProduct, name => RunningPrograms.Paths(name), RunMsiexecAsync)
            : null;
    }

    public bool IsInstalled() => findProduct() is not null;

    public async Task<string?> RemoveAsync()
    {
        if (findProduct() is not { } product) return null;
        if (InUse() is { } reason) return reason;

        int code;
        try
        {
            code = await msiexec($"/x {product} /passive REBOOT=ReallySuppress");
        }
        catch (Win32Exception)
        {
            return "Windows Installer couldn't be started.";
        }

        // Asked again, because this is what matters: a removal that finishes at the next restart has its own exit codes.
        if (findProduct() is null) return null;
        return code switch
        {
            1602 => "Windows didn't get permission to remove it.",
            1618 => "Windows is busy installing something else.",
            _ => $"Windows Installer couldn't remove it (error {code}).",
        };
    }

    /// <summary>Why it can't be removed now. Windows Installer would close its programs, or leave their files behind.</summary>
    private string? InUse()
    {
        // The command-line polyterm.exe has the same name, as far as Windows is concerned. vcxsrv is the X server.
        var app = running("PolyTerm").Concat(running("vcxsrv")).ToList();
        if (app.Any(IsInIt)) return "It's open. Close it first.";
        if (running("polyterm-mcp").Any(IsInIt))
            return "An AI tool is using its MCP server. Give the tool the path below and restart it, then try again.";
        // One whose path can't be read is another user's, and could be either copy.
        return app.Contains(null) ? "PolyTerm is open for another user of this computer. It has to be closed there first." : null;
    }

    private bool IsInIt(string? path) => path?.StartsWith(Folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true;

    private static bool IsSameFolder(string folder, string? other) => other is not null && string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)),
        StringComparison.OrdinalIgnoreCase);

    private static async Task<int> RunMsiexecAsync(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), arguments)
        {
            WorkingDirectory = Environment.SystemDirectory,
        })!;
        await process.WaitForExitAsync();
        return process.ExitCode;
    }

    /// <summary>
    /// Asks Windows Installer, and not the list of installed apps, which has both kinds of install in the same place.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static string? FindProduct()
    {
        const int machineContext = 4; // MSIINSTALLCONTEXT_MACHINE
        var product = new char[39]; // A GUID in braces, and the null after it.
        for (uint i = 0; MsiEnumRelatedProducts(UpgradeCode, 0, i, product) == 0; i++)
        {
            var code = new string(product, 0, 38);
            uint length = 0;
            // It fails for one that's installed for just a user.
            if (MsiGetProductInfoEx(code, null, machineContext, "VersionString", null, ref length) == 0) return code;
        }
        return null;
    }

    [LibraryImport("msi.dll", EntryPoint = "MsiEnumRelatedProductsW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, [Out] char[] productCode);

    [LibraryImport("msi.dll", EntryPoint = "MsiGetProductInfoExW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint MsiGetProductInfoEx(
        string productCode, string? userSid, int context, string property, [Out] char[]? value, ref uint length);
}
