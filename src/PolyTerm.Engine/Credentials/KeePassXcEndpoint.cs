using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace PolyTerm.Engine.Credentials;

/// <summary>
/// Where KeePassXC listens for browser-integration clients (<c>BrowserShared::localServerPath</c>): a named pipe on
/// Windows, a Unix socket elsewhere.
/// </summary>
/// <param name="PipeName">The Windows pipe, or null to use a socket.</param>
/// <param name="SocketPaths">The places the socket can be, tried in order.</param>
public sealed record KeePassXcEndpoint(string? PipeName, IReadOnlyList<string> SocketPaths)
{
    private const string ServerName = "org.keepassxc.KeePassXC.BrowserServer";

    /// <summary>Where KeePassXC's settings are, for telling the user. macOS keeps them in the app's own menu.</summary>
    public static string SettingsMenu => OperatingSystem.IsMacOS() ? "KeePassXC → Settings" : "Tools → Settings";

    /// <summary>Where the user's own KeePassXC listens.</summary>
    public static KeePassXcEndpoint Default()
    {
        if (OperatingSystem.IsWindows())
            return new($"{ServerName}_{Environment.GetEnvironmentVariable("USERNAME")}", []);
        if (OperatingSystem.IsMacOS())
            return new(null, [Path.Combine(MacUserTempDirectory(), ServerName)]);
        return new(null, LinuxSocketPaths(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
    }

    /// <summary>
    /// There is no fallback to a shared temporary folder, where another user could put a socket of their own: a
    /// desktop session sets <c>XDG_RUNTIME_DIR</c>.
    /// </summary>
    /// <param name="runtimeDirectory"><c>XDG_RUNTIME_DIR</c>, or null when it isn't set.</param>
    /// <param name="home">The user's home folder, or empty when it doesn't exist.</param>
    internal static IReadOnlyList<string> LinuxSocketPaths(string? runtimeDirectory, string home)
    {
        var paths = new List<string>();
        if (!string.IsNullOrEmpty(runtimeDirectory))
        {
            // The second is where older versions listened; newer ones leave a link there, except as a Flatpak.
            paths.Add(Path.Combine(runtimeDirectory, "app", "org.keepassxc.KeePassXC", ServerName));
            paths.Add(Path.Combine(runtimeDirectory, ServerName));
        }

        // Empty when the home folder doesn't exist: the path would then be in the current folder (issue #751).
        if (Path.IsPathRooted(home))
            paths.Add(Path.Combine(home, "snap", "keepassxc", "common", ServerName));
        return paths;
    }

    // Not PipeOptions.CurrentUserOnly: that compares the pipe's owner with this process's default owner only, which
    // is the Administrators group when PolyTerm runs elevated, so it would refuse the user's own KeePassXC.
    [SupportedOSPlatform("windows")]
    private static bool IsOurs(PipeStream pipe)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        return owner is not null && (owner.Equals(identity.User) || owner.Equals(identity.Owner));
    }

    // KeePassXC ignores TMPDIR on macOS and asks the system, so Path.GetTempPath() can name another folder.
    private static string MacUserTempDirectory()
    {
        const int CsDarwinUserTempDir = 65537;
        var buffer = new byte[1024];
        var length = (int)ConfStr(CsDarwinUserTempDir, buffer, (nuint)buffer.Length);
        return length > 1 && length <= buffer.Length
            ? Encoding.UTF8.GetString(buffer, 0, length - 1)
            : Path.GetTempPath();
    }

    [DllImport("libc", EntryPoint = "confstr")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern nuint ConfStr(int name, byte[] buffer, nuint length);

    /// <exception cref="KeePassXcNotRunningException">Nothing answered.</exception>
    internal async Task<Stream> OpenAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        Exception? failure = null;

        if (PipeName is not null)
        {
            var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await pipe.ConnectAsync(limit.Token).ConfigureAwait(false);

                // Another user's pipe of the same name would be given the pairing key.
                if (OperatingSystem.IsWindows() && IsOurs(pipe)) return pipe;

                await pipe.DisposeAsync().ConfigureAwait(false);
                throw new KeePassXcException("The KeePassXC pipe belongs to another user, so PolyTerm won't use it.");
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is OperationCanceledException or IOException or UnauthorizedAccessException or TimeoutException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                failure = ex;
            }
        }

        // A KeePassXC that has quit leaves its socket file behind, so try each path rather than the first that exists.
        foreach (var path in SocketPaths)
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), limit.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is OperationCanceledException or SocketException or ArgumentException)
            {
                socket.Dispose();
                failure = ex;
            }
        }

        ct.ThrowIfCancellationRequested();
        throw new KeePassXcNotRunningException(failure);
    }
}
