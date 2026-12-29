using System.ComponentModel;
using System.Diagnostics;
using PolyTerm.Engine;

namespace PolyTerm.Mcp;

/// <summary>Starts PolyTerm for a tool call that finds it isn't running.</summary>
internal interface IAppStarter
{
    /// <summary>Whether the user allows it. Asked for each call, so that changing the setting needs no restart.</summary>
    bool IsEnabled { get; }

    /// <summary>
    /// Waits until no other <c>polyterm-mcp</c> is starting PolyTerm, and keeps others waiting until it's disposed.
    /// </summary>
    Task<IDisposable> TakeTurnAsync(CancellationToken ct);

    /// <summary>Whether this copy of PolyTerm is running, answering or not.</summary>
    bool IsRunning();

    /// <summary>Starts PolyTerm, without waiting for it to answer.</summary>
    /// <exception cref="InvalidOperationException">It can't be started. The message is for the user.</exception>
    void Start();
}

/// <summary>
/// Starts the PolyTerm that this <c>polyterm-mcp</c> came with (issue #195). Every package has it in the folder above.
/// PolyTerm has to outlive the agent, and must not get <c>polyterm-mcp</c>'s output, which is the MCP stream.
/// </summary>
/// <param name="serverFolder">The folder <c>polyterm-mcp</c> is in.</param>
internal sealed class AppStarter(string serverFolder) : IAppStarter
{
    private const string LockName = "mcp-start.lock";

    private readonly string _app = Path.Combine(
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(serverFolder))) ?? serverFolder,
        OperatingSystem.IsWindows() ? "PolyTerm.exe" : "PolyTerm");

    public bool IsEnabled => McpStartApp.IsEnabled();

    public async Task<IDisposable> TakeTurnAsync(CancellationToken ct)
    {
        var path = Path.Combine(DataFolder.Open(), LockName);
        while (true)
        {
            try
            {
                // The system lets go of it if this process ends, however it ends. The file itself stays.
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    public bool IsRunning()
    {
        var found = false;
        foreach (var process in Process.GetProcessesByName("PolyTerm"))
        {
            using (process)
            {
                try
                {
                    found |= string.Equals(process.MainModule?.FileName, _app,
                        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // It has just ended, or it's another user's.
                }
            }
        }
        return found;
    }

    public void Start()
    {
        if (!File.Exists(_app))
            throw new InvalidOperationException($"PolyTerm isn't running, and it can't be started because it isn't at {_app}.");
        // Avalonia draws through X11, on Wayland too.
        if (OperatingSystem.IsLinux() && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            throw new InvalidOperationException(
                "PolyTerm isn't running, and it can't be started because this MCP server has no DISPLAY to open a window on. Start PolyTerm and try again.");

        // From this process, because a program started through the Windows shell gets exactly what this one has.
        foreach (var name in AgentVariables(Environment.GetEnvironmentVariables().Keys.Cast<string>()))
            Environment.SetEnvironmentVariable(name, null);

        try
        {
            using var _ = Process.Start(StartInfo(_app, HomeFolder()));
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            throw new InvalidOperationException($"PolyTerm isn't running, and it couldn't be started: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// What Claude Code sets for the programs it starts. PolyTerm would pass it on to the user's local shells, where
    /// Claude's session token has no business, and where Claude and git would act as if an agent had run them.
    /// </summary>
    internal static List<string> AgentVariables(IEnumerable<string> names)
    {
        var all = names.ToList();
        if (!all.Contains("CLAUDECODE")) return [];
        return [.. all.Where(name =>
            name is "CLAUDECODE" or "AI_AGENT" or "GIT_EDITOR" or "NoDefaultCurrentDirectoryInExePath"
            // The user's own choice of where Claude keeps its settings.
            || (name.StartsWith("CLAUDE_", StringComparison.Ordinal) && name != "CLAUDE_CONFIG_DIR"))];
    }

    /// <summary>How to start <paramref name="app"/> so that nothing ties it to this process or the agent's terminal.</summary>
    internal static ProcessStartInfo StartInfo(string app, string workingFolder)
    {
        // Not the agent's folder, which PolyTerm would hold on to and open local shells in.
        if (OperatingSystem.IsWindows())
            // Through the shell, so that it inherits no handles.
            return new ProcessStartInfo(app) { UseShellExecute = true, WorkingDirectory = workingFolder };

        const string quiet = "\"$@\" < /dev/null > /dev/null 2>&1";
        string[] command;
        if (OperatingSystem.IsMacOS())
            command = BundleOf(app) is { } bundle
                // -n: it isn't running, and another copy of PolyTerm that is would only be brought to the front.
                ? ["-c", $"exec {quiet}", "sh", "/usr/bin/open", "-n", bundle]
                // macOS has no setsid. "set -m" gives it a process group of its own, which Ctrl+C in the agent's
                // terminal doesn't reach. Without it, "&" also makes PolyTerm and all its shells ignore Ctrl+C.
                : ["-c", $"set -m; {quiet} &", "sh", app];
        else
            command = ["-c", $"exec {quiet}", "sh", "setsid", app];
        return new ProcessStartInfo("/bin/sh", command) { WorkingDirectory = workingFolder };
    }

    /// <summary>The <c>.app</c> that <paramref name="app"/> is the program of, or null for a copy from the tarball.</summary>
    internal static string? BundleOf(string app)
    {
        const string inside = ".app/Contents/MacOS/PolyTerm";
        return app.EndsWith(inside, StringComparison.Ordinal) ? app[..^"/Contents/MacOS/PolyTerm".Length] : null;
    }

    private static string HomeFolder()
    {
        try
        {
            var home = DataFolder.HomeFolder();
            if (Directory.Exists(home)) return home;
        }
        catch (DataFolderException) { }
        return Path.GetTempPath();
    }
}
