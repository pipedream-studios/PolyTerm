using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Covers the bridge from an inbound channel to the local X server (<see cref="X11.X11Forwarder"/>), against a
/// real Linux sshd with <c>X11Forwarding yes</c> and a real local X server.
/// </summary>
/// <remarks>
/// Both are set up by hand (see <c>SshTestServer</c> in the FlaUI tests), and the test is skipped without
/// them. MobaXterm's X server works, started with a generated xauth cookie
/// (<c>-auth &lt;DefaultXauthorityPath&gt; -listen tcp -multiwindow</c>): with access control turned off
/// instead, the test wouldn't notice if swapping the cookie (<see cref="X11.X11ConnectionSetupRewriter"/>) was
/// broken. It looks for the client with MobaXterm's <c>xlsclients</c>, which lists those that finished the X11
/// handshake.
/// </remarks>
public sealed class SshX11InboundBridgeTests
{
    private static readonly string? TestHost = Environment.GetEnvironmentVariable("POLYTERM_TEST_SSH_HOST");
    private static readonly string? TestUsername = Environment.GetEnvironmentVariable("POLYTERM_TEST_SSH_USERNAME");
    private const string TargetClientName = "xclock";

    private static readonly string DefaultXauthorityPath = Path.Combine(Path.GetTempPath(), "x11test", "Xauthority");

    private static readonly string DefaultXlsclientsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MobaXterm", "slash", "bin", "xlsclients.exe");

    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    [Fact]
    public async Task X11Forwarder_BridgesARealInboundXclockConnectionToTheLocalXServer()
    {
        var keyPath = Environment.GetEnvironmentVariable("POLYTERM_TEST_SSH_KEY");
        Assert.SkipWhen(string.IsNullOrEmpty(keyPath) || !File.Exists(keyPath) || string.IsNullOrEmpty(TestHost) || string.IsNullOrEmpty(TestUsername),
            $"POLYTERM_TEST_SSH_KEY/POLYTERM_TEST_SSH_HOST/POLYTERM_TEST_SSH_USERNAME not set, or the key file '{keyPath}' doesn't exist.");

        var xauthPath = Environment.GetEnvironmentVariable("POLYTERM_TEST_XAUTHORITY") ?? DefaultXauthorityPath;
        var xlsclientsPath = Environment.GetEnvironmentVariable("POLYTERM_TEST_XLSCLIENTS") ?? DefaultXlsclientsPath;
        Assert.SkipWhen(!File.Exists(xauthPath) || !File.Exists(xlsclientsPath),
            $"no local X server set up (expected an Xauthority at '{xauthPath}' and xlsclients at '{xlsclientsPath}').");

        // The Xauthority file surviving on disk doesn't mean the X server process is still running (it
        // was started separately, by hand, and is just as easily stopped again by hand) - check it's
        // actually reachable too, so this skips gracefully rather than failing when it isn't.
        Assert.SkipUnless(X11DisplayEndpoint.Resolve("127.0.0.1:0", isWindows: true).IsReachable(TimeSpan.FromMilliseconds(500)),
            "no local X server currently listening on 127.0.0.1:6000.");

        // XauthCookieStore reads this directly (see its own doc comment) - the real cookie the local X
        // server was started with, so X11ConnectionSetupRewriter has something real to substitute the
        // fake wire cookie for.
        Environment.SetEnvironmentVariable("XAUTHORITY", xauthPath);

        var profile = new ConnectionProfile
        {
            Name = "x11-inbound-bridge-test", ProtocolId = "ssh", Host = TestHost!, Port = 22,
            Settings = new Dictionary<string, JsonElement>
            {
                ["username"]       = JsonSerializer.SerializeToElement(TestUsername!),
                ["privateKeyPath"] = JsonSerializer.SerializeToElement(keyPath),
                ["x11Forwarding"]  = JsonSerializer.SerializeToElement(true),
            },
        };
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
        };
        var session = new SshSession(ctx, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await session.ConnectAsync(cts.Token);
        session.State.Should().Be(SessionState.Connected);
        session.Terminal.Should().NotBeNull("a connected SSH session with x11Forwarding enabled should still have a normal shell channel");

        // "echo DISPLAY=..." and "xauth list" are printed real remote-side evidence (not asserted on -
        // just visible in test output) that sshd actually allocated a forwarded display and its own
        // xauth entry for this session, before xclock tries to use it.
        var outputBuf = new StringBuilder();
        session.Terminal!.OutputReceived += (_, data) => outputBuf.Append(Encoding.UTF8.GetString(data.Span));
        await session.Terminal!.SendInputAsync(Encoding.UTF8.GetBytes("echo DISPLAY=$DISPLAY; xauth list; xclock &\n"), cts.Token);

        var found = false;
        try
        {
            found = await WaitForClientAsync(xlsclientsPath, TargetClientName, TimeSpan.FromSeconds(15));
        }
        finally
        {
            Console.WriteLine($"Remote terminal output:\n{outputBuf}");
            // Best-effort cleanup regardless of outcome - the remote xclock process would otherwise
            // outlive this test (it isn't tied to the shell's own lifetime once backgrounded).
            try { await session.Terminal!.SendInputAsync(Encoding.UTF8.GetBytes("pkill xclock\n"), cts.Token); }
            catch { /* best-effort */ }
            await session.DisconnectAsync(TestContext.Current.CancellationToken);
            await session.DisposeAsync();
        }

        found.Should().BeTrue(
            $"a real '{TargetClientName}' process on the remote host, run through a real inbound X11 " +
            "channel via X11Forwarder, should complete a real X11 connection handshake with the local " +
            "X server - confirmed independently via xlsclients, not just inferred from the SSH side");
    }

    private static async Task<bool> WaitForClientAsync(string xlsclientsPath, string clientName, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var output = await RunXlsclientsAsync(xlsclientsPath).ConfigureAwait(false);
            if (output.Contains(clientName, StringComparison.OrdinalIgnoreCase)) return true;
            await Task.Delay(500).ConfigureAwait(false);
        }
        return false;
    }

    private static async Task<string> RunXlsclientsAsync(string xlsclientsPath)
    {
        var psi = new ProcessStartInfo(xlsclientsPath)
        {
            ArgumentList = { "-display", "127.0.0.1:0", "-l" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start xlsclients.");
        var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        proc.WaitForExit(5000);
        return stdout;
    }
}
