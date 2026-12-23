using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PolyTerm.App.Updates;

/// <summary>What installing an update on macOS (issue #692) and Linux (issue #693) have in common.</summary>
internal static class UnixUpdate
{
    /// <summary>The list of files that a tarball comes with.</summary>
    private const string ManifestName = "MANIFEST.txt";

    public const string CantChange = "PolyTerm can't update itself because it can't change the folder it's in.";

    /// <summary>For the script to start, which takes no time.</summary>
    private static readonly TimeSpan s_startLimit = TimeSpan.FromSeconds(60);

    /// <summary>What to say when a <c>polyterm-mcp</c> from <paramref name="folder"/> is running. It carries on, as the old version.</summary>
    public static string? McpNotice(string folder) =>
        RunningPrograms.Paths("polyterm-mcp").Any(path => path?.StartsWith(folder + "/", StringComparison.Ordinal) == true)
            ? "Restart any AI tools using PolyTerm's MCP server afterwards."
            : null;

    /// <summary>Why <paramref name="folder"/> can't be replaced by the new version's, which takes everything in it away.</summary>
    public static string? FilesObstacle(string folder)
    {
        try
        {
            var manifest = Path.Combine(folder, ManifestName);
            if (!File.Exists(manifest)) return "This copy didn't come from a PolyTerm download, so it can't update itself.";

            var known = File.ReadLines(manifest).Append(ManifestName).ToHashSet(StringComparer.Ordinal);
            // Hidden files too, which are left out unless asked for.
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.None };
            var extra = Directory.EnumerateFiles(folder, "*", everything)
                .Where(file => Path.GetFileName(file) != ".DS_Store") // The Finder's own, in any folder it has shown.
                .Select(file => Path.GetRelativePath(folder, file))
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

    /// <summary>Whether <paramref name="program"/> ended without an error. What it says goes nowhere.</summary>
    public static async Task<bool> RunAsync(string program, string[] arguments, CancellationToken cancel)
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
    /// Starts one of the scripts built in to PolyTerm, and returns once it says it's ready.
    /// </summary>
    /// <param name="launcher">A program and its arguments to start the script's shell with, or empty for none.</param>
    public static async Task StartHelperAsync(string scriptName, string[] arguments, CancellationToken cancel, params string[] launcher)
    {
        using var stream = typeof(UnixUpdate).Assembly.GetManifestResourceStream(scriptName)!;
        using var reader = new StreamReader(stream);
        var script = await reader.ReadToEndAsync(cancel);
        string[] command = [.. launcher, "/bin/sh", "-c", script, "polyterm-update", .. arguments];
        using var helper = Process.Start(new ProcessStartInfo(command[0], command[1..]) { RedirectStandardOutput = true })!;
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

    public static bool CanWrite(string path) => Access(CString(path), WriteAccess) == 0;

    public static bool IsReadOnly(string path) =>
        Access(CString(path), WriteAccess) != 0 && Marshal.GetLastPInvokeError() == ReadOnlyFileSystem;

    /// <summary><paramref name="path"/> with every symlink on the way followed, or null when there's nothing there.</summary>
    public static string? RealPath(string path)
    {
        var resolved = new byte[MaxPath];
        return RealPath(CString(path), resolved) == 0 ? null : Encoding.UTF8.GetString(resolved, 0, Array.IndexOf(resolved, (byte)0));
    }

    private static byte[] CString(string text) => Encoding.UTF8.GetBytes(text + '\0');

    // W_OK, EROFS and PATH_MAX. macOS's PATH_MAX is smaller.
    private const int WriteAccess = 2;
    private const int ReadOnlyFileSystem = 30;
    private const int MaxPath = 4096;

    [DllImport("libc", EntryPoint = "access", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int Access(byte[] path, int mode);

    [DllImport("libc", EntryPoint = "realpath")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern nint RealPath(byte[] path, byte[] resolved);
}
