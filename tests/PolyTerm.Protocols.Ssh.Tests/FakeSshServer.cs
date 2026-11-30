using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// A real, ad-hoc Windows OpenSSH server (<c>sshd.exe</c>) — not a hand-rolled fake. SSH-2 requires
/// real Diffie-Hellman key exchange and host-key signing; hand-rolling that (the way
/// <c>FakeRfbServer</c> hand-rolls VNC's much simpler handshake) would be a large, high-risk
/// undertaking on its own. Windows ships an OpenSSH Server binary at
/// <c>C:\Windows\System32\OpenSSH\sshd.exe</c> that runs perfectly well ad-hoc — no service
/// registration, no admin rights, no Docker — confirmed empirically before building this fixture:
/// see docs/testing.md's SSH section. Generates a throwaway ed25519 host key and client key pair per
/// instance (via <c>ssh-keygen.exe</c>, the same tool alongside <c>sshd.exe</c>), binds to a random
/// loopback port, and requires <see cref="PolyTerm.Protocols.Ssh"/>'s own key-file auth path
/// (<c>ConnectionProfile.Settings["privateKeyPath"]</c>) — no vault/credential involvement.
/// </summary>
internal sealed class FakeSshServer : IAsyncDisposable
{
    private static readonly string OpenSshDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.System), "OpenSSH");
    private static readonly string SshdPath = Path.Combine(OpenSshDir, "sshd.exe");
    private static readonly string SshKeygenPath = Path.Combine(OpenSshDir, "ssh-keygen.exe");
    private static readonly string SftpServerPath = Path.Combine(OpenSshDir, "sftp-server.exe");

    private readonly string _workDir;
    private string _configPath = "";
    private Process? _process;

    public int Port { get; }
    public string ClientPrivateKeyPath { get; }
    public string Username { get; } = Environment.UserName;

    private FakeSshServer(int port, string workDir)
    {
        Port = port;
        _workDir = workDir;
        ClientPrivateKeyPath = Path.Combine(workDir, "client_key");
    }

    /// <summary>Generates throwaway keys, writes a minimal config, and starts <c>sshd.exe</c>. Throws if Windows OpenSSH Server isn't installed at the well-known path.</summary>
    public static Task<FakeSshServer> StartAsync(CancellationToken ct = default) => StartAsync(withSftp: true, ct);

    /// <summary>
    /// As <see cref="StartAsync(CancellationToken)"/>, but with <paramref name="withSftp"/> false the
    /// config has no <c>Subsystem sftp</c> line, like network gear (Brocade, Cisco, Juniper) that offers
    /// a shell but no SFTP.
    /// </summary>
    public static Task<FakeSshServer> StartAsync(bool withSftp, CancellationToken ct = default) =>
        StartAsync(withSftp, ["ed25519"], sameClientAs: null, ct);

    /// <summary>A server with its own host key that accepts the same client key as <paramref name="other"/>.</summary>
    public static Task<FakeSshServer> StartImpostorAsync(FakeSshServer other, CancellationToken ct = default) =>
        StartAsync(withSftp: true, ["ed25519"], other, ct);

    /// <summary>A server with one host key of each of <paramref name="hostKeyTypes"/>, as <c>ssh-keygen -t</c> names them.</summary>
    public static Task<FakeSshServer> StartWithHostKeysAsync(string[] hostKeyTypes, CancellationToken ct = default) =>
        StartAsync(withSftp: true, hostKeyTypes, sameClientAs: null, ct);

    /// <summary>
    /// The SHA-256 fingerprint of the host key of <paramref name="keyType"/>, as <c>ssh-keygen -lf</c> prints
    /// it without the <c>SHA256:</c>. Worked out from the public key file, not by PolyTerm or SSH.NET.
    /// </summary>
    public string HostKeySha256(string keyType)
    {
        var publicKey = File.ReadAllText(HostKeyPath(_workDir, keyType) + ".pub").Split(' ')[1];
        return Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(publicKey))).TrimEnd('=');
    }

    private static string HostKeyPath(string workDir, string keyType) => Path.Combine(workDir, $"host_key_{keyType}");

    private static async Task<FakeSshServer> StartAsync(
        bool withSftp, string[] hostKeyTypes, FakeSshServer? sameClientAs, CancellationToken ct)
    {
        // Off Windows there's no Windows OpenSSH to run, so a test that needs this server reports
        // Skipped with the reason instead of Failed (#327). CI's macOS and Linux legs don't run this
        // project (PolyTerm.Portable.slnx), but VS Code's Test Explorer does. On Windows a missing
        // OpenSSH Server still fails below: the tests should run there.
        if (!OperatingSystem.IsWindows())
            Assert.Skip("FakeSshServer runs Windows OpenSSH (sshd.exe), so this test only runs on Windows.");

        if (!File.Exists(SshdPath))
            throw new InvalidOperationException(
                $"Windows OpenSSH Server not found at '{SshdPath}'. These tests need the optional " +
                "\"OpenSSH Server\" Windows feature installed (Settings > Apps > Optional Features) " +
                "— see docs/testing.md's SSH section.");

        var workDir = Path.Combine(Path.GetTempPath(), $"polyterm-sshd-test-{Guid.NewGuid()}");
        Directory.CreateDirectory(workDir);

        var clientKeyPath = Path.Combine(workDir, "client_key");
        foreach (var keyType in hostKeyTypes)
            await RunKeygenAsync(HostKeyPath(workDir, keyType), keyType, ct).ConfigureAwait(false);
        if (sameClientAs is null)
        {
            await RunKeygenAsync(clientKeyPath, ct).ConfigureAwait(false);
        }
        else
        {
            File.Copy(sameClientAs.ClientPrivateKeyPath, clientKeyPath);
            File.Copy(sameClientAs.ClientPrivateKeyPath + ".pub", clientKeyPath + ".pub");
        }

        var hostKeyLines = string.Join('\n',
            hostKeyTypes.Select(t => $"HostKey {ToForwardSlashes(HostKeyPath(workDir, t))}"));
        var port = GetFreePort();
        var configPath = Path.Combine(workDir, "sshd_config");
        await File.WriteAllTextAsync(configPath, $"""
            Port {port}
            ListenAddress 127.0.0.1
            {hostKeyLines}
            AuthorizedKeysFile {ToForwardSlashes(clientKeyPath)}.pub
            PasswordAuthentication no
            PubkeyAuthentication yes
            StrictModes no
            {(withSftp ? $"Subsystem sftp {ToForwardSlashes(SftpServerPath)}" : "")}

            """, ct).ConfigureAwait(false);

        var server = new FakeSshServer(port, workDir) { _configPath = configPath };
        server._process = StartSshdProcess(configPath);

        // sshd needs a moment to bind its listening socket before a client can connect.
        await WaitForPortOpenAsync(port, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);

        return server;
    }

    private static Process StartSshdProcess(string configPath) =>
        Process.Start(new ProcessStartInfo(SshdPath, $"-f \"{configPath}\" -D")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("Failed to start sshd.exe.");

    /// <summary>
    /// Kills the current <c>sshd.exe</c> process (simulating a dropped connection — e.g. the server
    /// crashing or the network dying) without deleting the host key/config, so
    /// <see cref="RestartOnSamePortAsync"/> can bring the exact same server identity back on the exact
    /// same port. A client mid-session sees this as an unexpected disconnect, the same as any real
    /// connectivity loss.
    /// </summary>
    public async Task StopAsync()
    {
        if (_process is not { HasExited: false } p) return;
        try { p.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        try { await p.WaitForExitAsync().ConfigureAwait(false); }
        catch { }
        p.Dispose();
        _process = null;
    }

    /// <summary>Starts a fresh <c>sshd.exe</c> using the exact same config/host key/port as the original — for <see cref="SshSession"/>'s auto-reconnect to find a real listener again.</summary>
    public async Task RestartOnSamePortAsync(CancellationToken ct = default)
    {
        await StopAsync().ConfigureAwait(false);
        _process = StartSshdProcess(_configPath);
        await WaitForPortOpenAsync(Port, TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
    }

    internal static Task RunKeygenAsync(string keyPath, CancellationToken ct) => RunKeygenAsync(keyPath, "ed25519", ct);

    private static async Task RunKeygenAsync(string keyPath, string keyType, CancellationToken ct)
    {
        // Both streams are redirected so ssh-keygen never inherits the test host's stdout (issue
        // #300): under xUnit v3 that stdout carries test results to the VSTest adapter, and a child
        // writing into it can corrupt a result message so it is silently dropped (#223). `-q` makes
        // output unlikely, but stdout is still drained (and discarded) so it can never fill and block
        // the child, and stderr is kept for the failure message.
        using var proc = Process.Start(new ProcessStartInfo(SshKeygenPath,
            $"-t {keyType} -f \"{keyPath}\" -N \"\" -q")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("Failed to start ssh-keygen.exe.");
        var stdout = proc.StandardOutput.ReadToEndAsync(ct);
        var stderr = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await stdout.ConfigureAwait(false);
        var error = (await stderr.ConfigureAwait(false)).Trim();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException(
                $"ssh-keygen.exe exited with code {proc.ExitCode}. stderr: {(error.Length > 0 ? error : "(empty)")}");
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // small race window between releasing this and sshd binding it — acceptable for test purposes
        return port;
    }

    private static async Task WaitForPortOpenAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
        throw new TimeoutException($"sshd.exe did not start listening on port {port} within {timeout}.");
    }

    private static string ToForwardSlashes(string path) => path.Replace('\\', '/');

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);

        try { Directory.Delete(_workDir, recursive: true); }
        catch { } // best-effort cleanup
    }
}
