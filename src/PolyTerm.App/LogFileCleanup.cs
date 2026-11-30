using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PolyTerm.App;

/// <summary>
/// Retention for <see cref="FileLog"/>'s files, across every copy of the app: files not written for
/// <see cref="MaxAge"/> are deleted, then the oldest ones while the folder's logs are over the size cap.
/// Only <c>polyterm-p*.log</c> files are touched, so crash reports keep their own rules
/// (<see cref="CrashLog"/>).
/// </summary>
internal static partial class LogFileCleanup
{
    /// <summary>The start of every log file's name; the process ID follows it.</summary>
    internal const string FilePrefix = "polyterm-p";

    /// <summary>How long a log file is kept after it was last written.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    /// <summary>The size all the log files together are kept to.</summary>
    internal const long MaxTotalBytes = 50 * 1024 * 1024;

    // polyterm-p1234-20260131.log, or polyterm-p1234-20260131_002.log after a size roll.
    [GeneratedRegex(@"\Apolyterm-p(?<pid>[0-9]+)-[0-9]{8}(_[0-9]{3,})?\.log\z")]
    private static partial Regex FileName();

    /// <summary>
    /// Applies the age limit, then the size limit. Never deletes <paramref name="currentFile"/>. The size
    /// limit also spares the newest file of every other running copy, which it may still be writing to.
    /// Never throws; a file that can't be deleted is left for next time.
    /// </summary>
    /// <param name="directory">The log folder.</param>
    /// <param name="currentFile">The file this process has just opened.</param>
    /// <param name="processId">This process's ID.</param>
    /// <param name="sizeLimit">What the files may add up to, in bytes.</param>
    /// <param name="utcNow">The time ages are measured from.</param>
    /// <param name="isRunning">Whether a process ID belongs to a running process.</param>
    internal static void Run(string directory, string currentFile, int processId, long sizeLimit, DateTime utcNow, Func<int, bool> isRunning)
    {
        try
        {
            var currentName = Path.GetFileName(currentFile);
            var files = new List<LogFile>();
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(FilePrefix + "*.log"))
            {
                var match = FileName().Match(file.Name);
                if (!match.Success || !int.TryParse(match.Groups["pid"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var owner))
                    continue;
                if (string.Equals(file.Name, currentName, StringComparison.Ordinal))
                {
                    sizeLimit -= TryGetLength(file); // counts towards the total, but is never a candidate
                    continue;
                }

                files.Add(new LogFile(file, owner, file.LastWriteTimeUtc, TryGetLength(file)));
            }

            // An expired file is safe to delete even if its process is still running: anything it logs
            // now goes to a file with today's date.
            files.RemoveAll(f => utcNow - f.LastWriteUtc > MaxAge && TryDelete(f.File));

            var inUse = files
                .Where(f => f.ProcessId != processId)
                .GroupBy(f => f.ProcessId)
                .Where(group => isRunning(group.Key))
                .Select(group => group.MaxBy(f => f.LastWriteUtc)!.File.Name)
                .ToHashSet(StringComparer.Ordinal);

            var total = files.Sum(f => f.Length);
            foreach (var file in files.OrderBy(f => f.LastWriteUtc))
            {
                if (total <= sizeLimit) break;
                if (!inUse.Contains(file.File.Name) && TryDelete(file.File))
                    total -= file.Length;
            }
        }
        catch
        {
            // clean-up must never stop logging, or the app
        }
    }

    /// <summary>True when a process with this ID is running. A reused ID counts as running.</summary>
    internal static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch
        {
            return true; // can't tell, so keep its file
        }
    }

    // Another copy's clean-up can delete a file between listing it and reading it.
    private static long TryGetLength(FileInfo file)
    {
        try { return file.Length; }
        catch (IOException) { return 0; }
    }

    private static bool TryDelete(FileInfo file)
    {
        try
        {
            file.Delete();
            return true;
        }
        catch
        {
            return false; // on Windows, for example, another copy still has it open
        }
    }

    private sealed record LogFile(FileInfo File, int ProcessId, DateTime LastWriteUtc, long Length);
}
