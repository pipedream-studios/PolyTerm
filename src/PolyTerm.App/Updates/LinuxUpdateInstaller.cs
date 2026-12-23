using System.Globalization;
using System.IO;

namespace PolyTerm.App.Updates;

/// <summary>
/// Installs an update on Linux (issue #693). The new version is unpacked beside the old one while PolyTerm is still open.
/// A shell script (<c>linux-update.sh</c>) then waits for PolyTerm to close, and starts it again afterwards. A copy that
/// <c>install.sh</c> installed is updated with the new version's <c>install.sh</c>, which also sees to the links, the
/// menu entry and the icons. Any other copy is an unpacked tarball, and its folder is swapped for the new one.
/// </summary>
/// <param name="folder">The folder PolyTerm is running from.</param>
internal sealed class LinuxUpdateInstaller(string folder) : IUpdateInstaller
{
    private const string Program = "PolyTerm";

    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    public string FileExtension => ".tar.gz";

    public string? Obstacle => ObstacleFor(InstallRecord.Read(_folder));

    public string? Notice => UnixUpdate.McpNotice(_folder);

    private string? ObstacleFor(InstallRecord? record)
    {
        var target = record?.InstallFolder ?? _folder;
        if (Path.GetDirectoryName(target) is not { } parent || new DirectoryInfo(target).LinkTarget is not null)
            return "PolyTerm can't update itself in this folder. It needs an ordinary folder of its own.";
        // Such as one from "install.sh --system". PolyTerm never asks for an administrator's password.
        if (!UnixUpdate.CanWrite(parent) || !UnixUpdate.CanWrite(target)) return UnixUpdate.CantChange;
        if (record is not null)
        {
            // install.sh would fail on these after the new version is in place.
            string[] others = [record.BinFolder, Path.Combine(record.DataFolder, "applications"), Path.Combine(record.DataFolder, "icons", "hicolor")];
            if (others.FirstOrDefault(other => !CanWriteOrCreate(other)) is { } locked)
                return $"PolyTerm can't update itself because it can't change {locked}, which it was installed with.";
        }
        return UnixUpdate.FilesObstacle(_folder);
    }

    private static bool CanWriteOrCreate(string folder)
    {
        var existing = folder;
        while (!Path.Exists(existing) && Path.GetDirectoryName(existing) is { } parent) existing = parent;
        return UnixUpdate.CanWrite(existing);
    }

    public async Task StartAsync(VerifiedUpdate update, CancellationToken cancel)
    {
        // Only this one closes, and another would be left running without its files. One whose path can't be read is
        // another user's, and most likely their own copy.
        if (RunningPrograms.Paths(Program, exceptThis: true).Contains(Path.Combine(_folder, Program)))
            throw new UpdateException("PolyTerm is also open in another window. Close it there first.", canTryAgain: true);

        // Again, because the user may have put something in the folder since they were offered the update.
        var record = InstallRecord.Read(_folder);
        if (ObstacleFor(record) is { } obstacle) throw new UpdateException(obstacle, canTryAgain: true);

        var target = record?.InstallFolder ?? _folder;
        // Beside the target, so that a swap is only two renames.
        var work = Path.Combine(Path.GetDirectoryName(target)!, $".polyterm-update-{Path.GetRandomFileName()}");
        try
        {
            var unpacked = Directory.CreateDirectory(Path.Combine(work, "new")).FullName;
            // Run by root, tar would otherwise give the files to whoever built the release.
            if (!await UnixUpdate.RunAsync("tar", ["-xzf", update.FilePath, "-C", unpacked, "--no-same-owner"], cancel))
                throw new UpdateException("The new version couldn't be unpacked. Check that there's enough free space.", canTryAgain: true);
            foreach (var needed in new[] { Program, "install.sh" })
                if (!File.Exists(Path.Combine(unpacked, needed))) throw new InvalidDataException($"The update has no {needed}.");

            await StartHelperAsync(
                target, work, Path.GetDirectoryName(update.FilePath)!, Environment.ProcessId, record?.Arguments ?? [], cancel);
        }
        catch
        {
            Updater.DeleteFolder(work);
            throw;
        }
    }

    /// <summary>Starts <c>linux-update.sh</c>, which describes the arguments, and returns once it's waiting for <paramref name="processId"/>.</summary>
    internal static async Task StartHelperAsync(
        string target, string work, string download, int processId, string[] installArguments, CancellationToken cancel)
    {
        // A session of its own, so that closing the terminal PolyTerm was started from doesn't stop it.
        string[] launcher = ["setsid"];
        // systemd stops everything a service started when the service ends, so the script has to leave it. Desktops start
        // programs in scopes, which don't do that.
        string[] scope = ["systemd-run", "--user", "--scope", "--quiet", "--collect"];
        if (IsService(ReadCgroup()) && await UnixUpdate.RunAsync(scope[0], [.. scope[1..], "true"], cancel))
            launcher = [.. scope, .. launcher];

        await UnixUpdate.StartHelperAsync(
            "linux-update.sh",
            [target, work, download, processId.ToString(CultureInfo.InvariantCulture), .. installArguments], cancel, launcher);
    }

    /// <summary>Whether <c>/proc/self/cgroup</c> says that PolyTerm is running as a systemd service.</summary>
    internal static bool IsService(string cgroup) =>
        cgroup.Split('\n').Any(line => line.EndsWith(".service", StringComparison.Ordinal));

    private static string ReadCgroup()
    {
        try
        {
            return File.ReadAllText("/proc/self/cgroup");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}
