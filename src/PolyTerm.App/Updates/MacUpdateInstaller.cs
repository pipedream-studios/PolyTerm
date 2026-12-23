using System.Globalization;
using System.IO;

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

    private const string ReadOnly =
        "PolyTerm can't update itself while it's running from a disk image or another read-only place. Move it to Applications and open it from there.";
    private const string CantReplaceApp =
        "Your account can't change this copy of PolyTerm, so it can't update itself. You can download the new version and replace it in the Finder.";

    /// <summary>Which app an update has to be. An ad-hoc signature doesn't say whose it is: the signed checksum does that.</summary>
    private const string Requirement = "=identifier \"com.polyterm.PolyTerm\"";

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
            if (_folder.Contains("/AppTranslocation/", StringComparison.Ordinal) || UnixUpdate.IsReadOnly(target)) return ReadOnly;
            if (Path.GetDirectoryName(target) is not { } parent || new DirectoryInfo(target).LinkTarget is not null)
                return "PolyTerm can't update itself in this folder. It needs an ordinary folder of its own.";
            // Someone else's app in a shared folder could be moved, but not deleted afterwards. PolyTerm doesn't ask for an
            // administrator's password: macOS's prompt would name one of the system's tools, which no one should trust.
            if (!UnixUpdate.CanWrite(parent) || !UnixUpdate.CanWrite(target) || !UnixUpdate.CanWrite(_folder))
                return IsApp ? CantReplaceApp : UnixUpdate.CantChange;
            return IsApp ? null : UnixUpdate.FilesObstacle(_folder);
        }
    }

    public string? Notice
    {
        get
        {
            // Each build counts as a different app until there's a Developer ID signature.
            var notice = "If PolyTerm has saved passwords in your keychain, macOS will ask you to allow access to them again.";
            if (UnixUpdate.McpNotice(_folder) is { } mcp) notice += " " + mcp;
            return notice;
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
        if (!await UnixUpdate.RunAsync("/usr/bin/hdiutil", ["attach", "-quiet", "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", mount, image], cancel))
            throw new UpdateException("macOS couldn't open the update's disk image.", canTryAgain: true);
        try
        {
            if (!await UnixUpdate.RunAsync("/usr/bin/ditto", ["--noqtn", Path.Combine(mount, AppName), to], cancel))
                throw new UpdateException("The new version couldn't be copied from its disk image. Check that there's enough free space.", canTryAgain: true);
        }
        finally
        {
            // Not cancelled, or the image would stay mounted. Something like Spotlight can be looking at it.
            if (!await UnixUpdate.RunAsync("/usr/bin/hdiutil", ["detach", "-quiet", mount], CancellationToken.None))
                await UnixUpdate.RunAsync("/usr/bin/hdiutil", ["detach", "-quiet", "-force", mount], CancellationToken.None);
        }
        await CheckSignatureAsync(to, cancel);
    }

    internal static async Task CheckSignatureAsync(string app, CancellationToken cancel)
    {
        if (!await UnixUpdate.RunAsync("/usr/bin/codesign", ["--verify", "--deep", "--strict", "-R" + Requirement, app], cancel))
            throw new UpdateException("The new version's code signature isn't valid. Nothing was installed.", canTryAgain: false);
    }

    /// <summary>Unpacks the portable tarball, which has no folder of its own inside.</summary>
    private static async Task UnpackAsync(string tarball, string to, CancellationToken cancel)
    {
        Directory.CreateDirectory(to);
        // With macOS's own tar, which understands the extra files it puts in for a file's attributes.
        if (!await UnixUpdate.RunAsync("/usr/bin/tar", ["-xzf", tarball, "-C", to], cancel))
            throw new UpdateException("The new version couldn't be unpacked. Check that there's enough free space.", canTryAgain: true);
        if (!File.Exists(Path.Combine(to, Program))) throw new InvalidDataException($"The update has no {Program}.");
    }

    /// <summary>Starts <c>macos-update.sh</c>, which describes the arguments, and returns once it's waiting for <paramref name="processId"/>.</summary>
    internal static Task StartHelperAsync(string target, string work, string download, int processId, CancellationToken cancel) =>
        UnixUpdate.StartHelperAsync("macos-update.sh", [target, work, download, processId.ToString(CultureInfo.InvariantCulture)], cancel);
}
