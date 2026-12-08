using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Covers cancelling <see cref="SshSession.ConnectAsync"/> while the handshake is stalled (issue #423):
/// switching from <c>Task.Run(() => client.Connect(), ct)</c> to SSH.NET's <c>ConnectAsync(ct)</c> ensures
/// cancellation aborts promptly and closes the TCP socket instead of hanging until SSH.NET's 30-second timeout.
/// </summary>
public sealed class SshSessionConnectCancellationTests
{
    private sealed class TrustAllPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);

        public Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    [Fact]
    public async Task ConnectAsync_CancelledAgainstSilentServer_AbortsPromptly_AndClosesSocket()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var acceptTask = listener.AcceptTcpClientAsync(ct).AsTask();

        await using var session = new SshSession(new SessionContext
        {
            SessionId     = Guid.NewGuid(),
            Profile       = new ConnectionProfile { Name = "ssh-hang", ProtocolId = "ssh", Host = "127.0.0.1", Port = port },
            Credential    = new CredentialMaterial { Username = "test", Secret = "pw"u8.ToArray() },
            HostKeyPolicy = new TrustAllPolicy(),
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance);

        var errorRaised = false;
        session.ErrorOccurred += (_, _) => errorRaised = true;

        using var cancelCts = new CancellationTokenSource();
        var connectTask = session.ConnectAsync(cancelCts.Token);

        // Wait until the TCP handshake succeeds and SSH.NET is blocked waiting for the server's SSH banner.
        using var serverSide = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await cancelCts.CancelAsync();

        // Must abort well before SSH.NET's default 30-second socket timeout.
        await FluentActions.Awaiting(() => connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct))
            .Should().ThrowAsync<OperationCanceledException>();

        session.State.Should().Be(SessionState.Closed);
        errorRaised.Should().BeFalse("a cancelled connect is not a fatal connection error");

        // Confirm the client socket was actually closed (server reads EOF, not a lingering open socket).
        var buf = new byte[64];
        var stream = serverSide.GetStream();
        var readTask = Task.Run(async () =>
        {
            while (true)
            {
                var n = await stream.ReadAsync(buf, ct);
                if (n == 0) return 0;
            }
        }, ct);
        (await readTask.WaitAsync(TimeSpan.FromSeconds(5), ct)).Should().Be(0, "cancelling must close the TCP socket");
    }
}
