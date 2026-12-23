using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PolyTerm.App.Updates;

/// <summary>
/// Installs an update on macOS (issue #692), over <c>PolyTerm.app</c> or a portable folder. The new version is put
/// beside the old one while PolyTerm is still open. A shell script (<c>macos-update.sh</c>) then waits for PolyTerm to
/// close, swaps the two, and starts PolyTerm again.
/// </summary>
/// <param name="folder">The folder PolyTerm is running from.</param>
internal sealed class MacUpdateInstaller(string folder) : IUpdateInstaller
{
    private const string AppName = "PolyTerm.app";
    private const string Program = "PolyTerm";
    /// <summary>The list of files that the portable tarball comes with.</summary>
    private const string ManifestName = "MANIFEST.txt";

    private const string ReadOnly =
        "PolyTerm can't update itself while it's running from a disk image or another read-only place. Move it to Applications and open it from there.";
    private const string CantReplaceApp =
        "Your account can't change this copy of PolyTerm, so it can't update itself. You can download the new version and replace it in the Finder.";
    private const string CantChange = "PolyTerm can't update itself because it can't change the folder it's in.";

    /// <summary>Which app an update has to be. An ad-hoc signature doesn't say whose it is: the signed checksum does that.</summary>
    private const string Requirement = "=identifier \"com.polyterm.PolyTerm\"";

    /// <summary>For the script to start, which takes no time.</summary>
    private static readonly TimeSpan s_startLimit = TimeSpan.FromSeconds(60);

    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    /// <summary>What gets replaced: the app, or the portable folder.</summary>
    private string Target => IsApp ? Path.GetDirectoryName(Path.GetDirectoryName(_folder))! : _folder;

    private bool IsApp => _folder.EndsWith(".app/Contents/MacOS", StringComparison.OrdinalIgnoreCase);

    public string FileExtension => IsApp ? ".dmg" : ".tar.gz";

    public string? Obstacle
    {
        get
        {
            var target = Target;
            // macOS runs a downloaded app from a temporary read-only copy until it has been moved.
            if (_folder.Contains("/AppTranslocation/", StringComparison.Ordinal) || IsReadOnly(target)) return ReadOnly;
            if (Path.GetDirectoryName(target) is not { } parent || new DirectoryInfo(target).LinkTarget is not null)
                return "PolyTerm can't update itself in this folder. It needs an ordinary folder of its own.";
            // Someone else's app in a shared folder could be moved, but not deleted afterwards. PolyTerm doesn't ask for an
            // administrator's password: macOS's prompt would name one of the system's tools, which no one should trust.
            if (!CanWrite(parent) || !CanWrite(target) || !CanWrite(_folder)) return IsApp ? CantReplaceApp : CantChange;
            return IsApp ? null : PortableObstacle();
        }
    }

    public string? Notice
    {
        get
        {
            // Each build counts as a different app until there's a Developer ID signature.
            var notice = "If PolyTerm has saved passwords in your keychain, macOS will ask you to allow access to them again.";
            if (RunningPrograms.Paths("polyterm-mcp").Any(path => path?.StartsWith(_folder + "/", StringComparison.Ordinal) == true))
                notice += " Restart any AI tools using PolyTerm's MCP server afterwards.";
            return notice;
        }
    }

    /// <summary>Why the portable folder can't be swapped for the new version's. The swap takes everything in it away.</summary>
    private string? PortableObstacle()
    {
        try
        {
            var manifest = Path.Combine(_folder, ManifestName);
            if (!File.Exists(manifest)) return "This copy didn't come from a PolyTerm download, so it can't update itself.";

            var known = File.ReadLines(manifest).Append(ManifestName).ToHashSet(StringComparer.Ordinal);
            // Hidden files too, which are left out unless asked for.
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None };
            var extra = Directory.EnumerateFiles(_folder, "*", everything)
                .Where(file => Path.GetFileName(file) != ".DS_Store") // The Finder's own, in any folder it has shown.
                .Select(file => Path.GetRelativePath(_folder, file))
                .FirstOrDefault(file => !known.Contains(file));
            return extra is null
                ? null
                : $"PolyTerm can't update itself while its folder has other files in it, such as {extra}. Move them out first.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CantChange;
        }
    }

    public async Task StartAsync(VerifiedUpdate update, CancellationToken cancel)
    {
        // Only this one closes, and another would be left running without its files.
        if (RunningPrograms.Paths(Program, exceptThis: true).Any(path => path is null || path == Path.Combine(_folder, Program)))
            throw new UpdateException(
                "PolyTerm is also open in another window, or for another user of this computer. Close it there first.", canTryAgain: true);

        // Again, because the user may have put something in the folder since they were offered the update.
        if (Obstacle is { } obstacle) throw new UpdateException(obstacle, canTryAgain: true);

        // Beside the target, so that the swap is only two renames.
        var work = Path.Combine(Path.GetDirectoryName(Target)!, $".polyterm-update-{Path.GetRandomFileName()}");
        var download = Path.GetDirectoryName(update.FilePath)!;
        try
        {
            var unpacked = Path.Combine(Directory.CreateDirectory(work).FullName, "new");
            await (IsApp ? CopyAppAsync(update.FilePath, unpacked, cancel) : UnpackAsync(update.FilePath, unpacked, cancel));
            await StartHelperAsync(Target, work, download, Environment.ProcessId, cancel);
        }
        catch
        {
            Updater.DeleteFolder(work);
            throw;
        }
    }

    /// <summary>Copies the app out of the disk image, and checks that its signature is whole.</summary>
    internal static async Task CopyAppAsync(string image, string to, CancellationToken cancel)
    {
        var mount = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(image)!, "mount")).FullName;
        if (!await RunAsync("/usr/bin/hdiutil", ["attach", "-quiet", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, image], cancel))
            throw new UpdateException("macOS couldn't open the update's disk image.", canTryAgain: true);
        try
        {
            if (!await RunAsync("/usr/bin/ditto", ["--noqtn", Path.Combine(mount, AppName), to], cancel))
                throw new UpdateException("The new version couldn't be copied from its disk image. Check that there's enough free space.", canTryAgain: true);
        }
        finally
        {
            // Not cancelled, or the image would stay mounted. Something like Spotlight can be looking at it.
            if (!await RunAsync("/usr/bin/hdiutil", ["detach", "-quiet", mount], CancellationToken.None))
                await RunAsync("/usr/bin/hdiutil", ["detach", "-quiet", "-force", mount], CancellationToken.None);
        }
        await CheckSignatureAsync(to, cancel);
    }

    internal static async Task CheckSignatureAsync(string app, CancellationToken cancel)
    {
        if (!await RunAsync("/usr/bin/codesign", ["--verify", "--deep", "--strict", "-R" + Requirement, app], cancel))
            throw new UpdateException("The new version's code signature isn't valid. Nothing was installed.", canTryAgain: false);
    }

    /// <summary>Unpacks the portable tarball, which has no folder of its own inside.</summary>
    private static async Task UnpackAsync(string tarball, string to, CancellationToken cancel)
    {
        Directory.CreateDirectory(to);
        // With macOS's own tar, which understands the extra files it puts in for a file's attributes.
        if (!await RunAsync("/usr/bin/tar", ["-xzf", tarball, "-C", to], cancel))
            throw new UpdateException("The new version couldn't be unpacked. Check that there's enough free space.", canTryAgain: true);
        if (!File.Exists(Path.Combine(to, Program))) throw new InvalidDataException($"The update has no {Program}.");
    }

    /// <summary>Whether <paramref name="program"/> ended without an error. What it says goes nowhere.</summary>
    private static async Task<bool> RunAsync(string program, string[] arguments, CancellationToken cancel)
    {
        // hdiutil asks on its input if an image has a licence to agree to, so it gets none.
        using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "exec \"$@\" < /dev/null > /dev/null 2>&1", "sh", program, .. arguments]))!;
        try
        {
            await process.WaitForExitAsync(cancel);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); }
            catch (Exception gone) when (gone is InvalidOperationException or Win32Exception) { }
            throw;
        }
        return process.ExitCode == 0;
    }

    /// <summary>
    /// Starts the script that waits for <paramref name="processId"/> to end, and returns once it's waiting. The arguments
    /// are described there.
    /// </summary>
    internal static async Task StartHelperAsync(
        string target, string work, string download, int processId, CancellationToken cancel)
    {
        using var stream = typeof(MacUpdateInstaller).Assembly.GetManifestResourceStream("macos-update.sh")!;
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(cancel);
        using var helper = Process.Start(new ProcessStartInfo("/bin/sh",
            ["-c", script, "polyterm-update", target, work, download, processId.ToString(CultureInfo.InvariantCulture)])
        {
            RedirectStandardOutput = true,
        })!;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(s_startLimit);
            if (await helper.StandardOutput.ReadLineAsync(limit.Token) != "ready")
                throw new UpdateException("The program that installs the update couldn't be started.", canTryAgain: true);
        }
        catch (Exception ex)
        {
            try { helper.Kill(entireProcessTree: true); }
            catch (Exception gone) when (gone is InvalidOperationException or Win32Exception) { }
            if (cancel.IsCancellationRequested || ex is UpdateException) throw;
            throw new UpdateException("The program that installs the update couldn't be started.", canTryAgain: true, ex);
        }
    }

    private static bool CanWrite(string path) => Access(CString(path), WriteAccess) == 0;

    private static bool IsReadOnly(string path) =>
        Access(CString(path), WriteAccess) != 0 && Marshal.GetLastPInvokeError() == ReadOnlyFileSystem;

    private static byte[] CString(string text) => Encoding.UTF8.GetBytes(text + '\0');

    // W_OK and EROFS.
    private const int WriteAccess = 2;
    private const int ReadOnlyFileSystem = 30;

    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Access(byte[] path, int mode);
}
