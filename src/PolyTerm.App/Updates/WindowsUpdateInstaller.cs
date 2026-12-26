using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace PolyTerm.App.Updates;

/// <summary>
/// Installs an update on Windows (issue #691), over an MSI install or a portable zip. Windows locks a running
/// program's files, so a hidden PowerShell (<c>windows-update.ps1</c>) does it once PolyTerm has closed, then starts
/// PolyTerm again. It runs as the user, so PolyTerm isn't started as an administrator after an MSI has been one.
/// </summary>
/// <param name="folder">The folder PolyTerm is running from.</param>
/// <param name="everyoneFolder">Where the MSI installed PolyTerm for everyone, or null. See <see cref="ReadMsiFolder"/>.</param>
/// <param name="userFolder">Where it installed one for just this user, or null. There can be both (issue #705).</param>
internal sealed class WindowsUpdateInstaller(string folder, string? everyoneFolder, string? userFolder) : IUpdateInstaller
{
    /// <summary>The list of files that the zip comes with. Its paths have forward slashes.</summary>
    internal const string ManifestName = "MANIFEST.txt";
    private const string Exe = "PolyTerm.exe";

    /// <summary>PowerShell takes a second or so to start, and longer on a busy computer.</summary>
    private static readonly TimeSpan s_startLimit = TimeSpan.FromSeconds(60);

    private readonly string _folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    private readonly bool _isForEveryone = IsSameFolder(folder, everyoneFolder);
    private readonly bool _isForUser = IsSameFolder(folder, userFolder);

    private bool IsMsi => _isForEveryone || _isForUser;

    public string FileExtension => IsMsi ? ".msi" : ".zip";

    public string? Obstacle => IsMsi ? null : PortableObstacle();

    public string? Notice => RunningPrograms.Paths("polyterm-mcp").Any(path => path is not null && IsInFolder(path))
        ? "AI tools using PolyTerm's MCP server will be disconnected, and may need restarting afterwards."
        : null;

    /// <summary>
    /// The folder the MSI put in the registry (<c>PolyTerm.wxs</c>), or null when it isn't installed. An install for
    /// everyone is in <see cref="RegistryHive.LocalMachine"/>, and one for just this user in
    /// <see cref="RegistryHive.CurrentUser"/>.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static string? ReadMsiFolder(RegistryHive hive)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(@"Software\PolyTerm");
        return key?.GetValue("InstallFolder") is string { Length: > 0 } value ? value : null;
    }

    /// <summary>Why the folder can't be swapped for the new version's. The swap takes everything in it away.</summary>
    private string? PortableObstacle()
    {
        try
        {
            var manifest = Path.Combine(_folder, ManifestName);
            if (!File.Exists(manifest)) return "This copy didn't come from a PolyTerm download, so it can't update itself.";

            if (Path.GetDirectoryName(_folder) is not { } parent || new DirectoryInfo(_folder).LinkTarget is not null)
                return "PolyTerm can't update itself in this folder. It needs an ordinary folder of its own.";

            var known = File.ReadLines(manifest).Append(ManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Hidden files too, which are left out unless asked for.
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None };
            var extra = Directory.EnumerateFiles(_folder, "*", everything)
                .Select(file => Path.GetRelativePath(_folder, file).Replace('\\', '/'))
                .FirstOrDefault(file => !known.Contains(file));
            if (extra is not null)
                return $"PolyTerm can't update itself while its folder has other files in it, such as {extra}. Move them out first.";

            // Asking what the user may do is unreliable on Windows, so try it.
            Directory.Delete(Directory.CreateDirectory(Path.Combine(parent, NewName())).FullName);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "PolyTerm can't update itself because it can't change the folder it's in.";
        }
    }

    public async Task StartAsync(VerifiedUpdate update, CancellationToken cancel)
    {
        // Only this one closes. The MSI would end the others and their sessions, and the zip would be stopped by them.
        // One whose path can't be read is another user's.
        if (RunningPrograms.Paths("PolyTerm", exceptThis: true).Any(path => path is null || IsSame(path, Path.Combine(_folder, Exe))))
            throw new UpdateException(
                "PolyTerm is also open in another window, or for another user of this computer. Close it there first.", canTryAgain: true);

        if (IsMsi)
        {
            await StartHelperAsync(MsiValues(update.FilePath), Environment.ProcessId, cancel);
            return;
        }

        // Again, because the user may have put something in the folder since they were offered the update.
        if (PortableObstacle() is { } obstacle) throw new UpdateException(obstacle, canTryAgain: true);

        // Beside the current folder, so that the swap is only two renames.
        var unpacked = Path.Combine(Path.GetDirectoryName(_folder)!, NewName());
        try
        {
            await Task.Run(() => ZipFile.ExtractToDirectoryAsync(update.FilePath, unpacked, cancel), cancel);
            if (!File.Exists(Path.Combine(unpacked, Exe))) throw new InvalidDataException($"The update has no {Exe}.");
            await StartHelperAsync(ZipValues(update.FilePath, unpacked), Environment.ProcessId, cancel);
        }
        catch
        {
            Updater.DeleteFolder(unpacked);
            throw;
        }
    }

    internal Dictionary<string, string> MsiValues(string msi) => new()
    {
        ["DOWNLOAD"] = Path.GetDirectoryName(msi)!,
        ["APP"] = Path.Combine(_folder, Exe),
        ["MSIEXEC"] = Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
        // With /qb in place of /passive, a polyterm-mcp that's running makes Windows ask, and its first choice fails
        // (issue #688). The folder is for an MSI that was installed somewhere other than Program Files.
        ["MSIARGUMENTS"] = $"/i \"{msi}\" /passive MSIRMSHUTDOWN=1 REBOOT=ReallySuppress INSTALLFOLDER=\"{_folder}\""
            // Without this, the MSI would install a second copy, for everyone.
            + (_isForUser ? " MSIINSTALLPERUSER=1" : ""),
        ["CLOSEFIRST"] = _isForUser ? "1" : "",
    };

    internal Dictionary<string, string> ZipValues(string zip, string unpacked) => new()
    {
        ["DOWNLOAD"] = Path.GetDirectoryName(zip)!,
        ["APP"] = Path.Combine(_folder, Exe),
        ["NEW"] = unpacked,
        ["OLDNAME"] = NewName(),
    };

    /// <summary>
    /// Starts the script that waits for <paramref name="processId"/> to end, and returns once it's waiting. The values
    /// go in environment variables, where nothing in a folder's name can be taken for part of the script.
    /// </summary>
    private static async Task StartHelperAsync(IReadOnlyDictionary<string, string> values, int processId, CancellationToken cancel)
    {
        using var helper = await LaunchHelperAsync(values, processId, redirectError: false, cancel);
    }

    /// <summary>
    /// Starts the helper PowerShell process and returns it once it has written <c>ready</c>. Production disposes the
    /// handle immediately via <see cref="StartHelperAsync"/>; tests keep it open with stderr redirected to record the
    /// script's exit code and errors when a run times out (issue #773).
    /// </summary>
    internal static async Task<Process> LaunchHelperAsync(
        IReadOnlyDictionary<string, string> values, int processId, bool redirectError, CancellationToken cancel, string? scriptPrelude = null)
    {
        using var stream = typeof(WindowsUpdateInstaller).Assembly.GetManifestResourceStream("windows-update.ps1")!;
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(cancel);
        if (scriptPrelude is not null) script = scriptPrelude + "\r\n" + script;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            // As a command, because a computer's policy can stop script files.
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", script },
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = redirectError,
            // Not PolyTerm's own, which is often its folder: a folder can't be renamed while a program is in it.
            WorkingDirectory = Environment.SystemDirectory,
        };
        foreach (var (name, value) in values) start.Environment["POLYTERM_UPDATE_" + name] = value;
        start.Environment["POLYTERM_UPDATE_PID"] = processId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // A PolyTerm started from PowerShell 7 has its modules' folder here, which Windows PowerShell can't use.
        start.Environment.Remove("PSModulePath");

        Process? helper = null;
        try
        {
            helper = Process.Start(start)!;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(s_startLimit);
            if (await helper.StandardOutput.ReadLineAsync(limit.Token) != "ready")
                throw new UpdateException("Windows PowerShell couldn't run the update.", canTryAgain: true);
            var started = helper;
            helper = null;
            return started;
        }
        catch (Exception ex)
        {
            try { helper?.Kill(); }
            catch (Exception gone) when (gone is InvalidOperationException or Win32Exception) { }
            if (cancel.IsCancellationRequested || ex is UpdateException) throw;
            throw new UpdateException("Windows PowerShell, which installs the update, couldn't be started.", canTryAgain: true, ex);
        }
        finally
        {
            helper?.Dispose();
        }
    }

    // Unlikely to be the name of anything of the user's.
    private static string NewName() => $".polyterm-update-{Path.GetRandomFileName()}";

    private bool IsInFolder(string path) => path.StartsWith(_folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool IsSameFolder(string folder, string? other) => other is not null && IsSame(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(other)));

    private static bool IsSame(string path, string other) => string.Equals(path, other, StringComparison.OrdinalIgnoreCase);
}
