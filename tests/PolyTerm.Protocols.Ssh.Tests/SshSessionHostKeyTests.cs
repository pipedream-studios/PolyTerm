using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Renci.SshNet.Common;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// What <see cref="SshSession"/> does about host keys, against real Windows OpenSSH servers
/// (<see cref="FakeSshServer"/>).
/// </summary>
public sealed class SshSessionHostKeyTests
{
    /// <summary>Trusts everything, and keeps what it was asked about.</summary>
    private sealed class RecordingHostKeyPolicy(params string[] trustedAlgorithms) : IHostKeyPolicy
    {
        public System.Collections.Concurrent.ConcurrentQueue<HostKeyInfo> Evaluated { get; } = new();

        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default)
        {
            Evaluated.Enqueue(key);
            return Task.FromResult(HostKeyDecision.Trust);
        }

        public Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(trustedAlgorithms);
    }

    /// <summary>Takes <c>delay</c> over its answer, as a person comparing fingerprints would, then gives <c>decision</c>.</summary>
    private sealed class SlowHostKeyPolicy(TimeSpan delay, HostKeyDecision decision) : IHostKeyPolicy
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        public async Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _asked);
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return decision;
        }

        public Task<IReadOnlyList<string>> GetTrustedAlgorithmsAsync(string host, int port, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private static async Task<SshSession> ConnectAsync(
        FakeSshServer server, int port, IHostKeyPolicy policy, CancellationToken ct, TimeSpan? handshakeTimeout = null)
    {
        var session = new SshSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "fake-ssh", ProtocolId = "ssh", Host = "127.0.0.1", Port = port,
                Settings = new Dictionary<string, JsonElement>
                {
                    ["privateKeyPath"] = JsonSerializer.SerializeToElement(server.ClientPrivateKeyPath),
                },
            },
            HostKeyPolicy = policy,
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance)
        {
            HandshakeTimeout = handshakeTimeout,
        };
        try
        {
            await session.ConnectAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return session;
    }

    // The handshake timeout is long enough for the retry to finish its own handshake inside it on a slow runner,
    // and the answer comes well after the first handshake's timeout has fired.
    private static readonly TimeSpan TestHandshakeTimeout = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan TestAnswerDelay = TimeSpan.FromSeconds(6);

    /// <summary>The failures a held-up handshake ends in are retried; a failed login, or anything else, is not.</summary>
    [Fact]
    public void OnlyHandshakeFailuresAreRetried()
    {
        SshSession.IsHandshakeFailure(new SshOperationTimeoutException("timed out")).Should().BeTrue();
        SshSession.IsHandshakeFailure(new SshConnectionException("aborted")).Should().BeTrue();
        // What a LoginGraceTime drop looks like to the caller (seen against OpenSSH 9.2).
        SshSession.IsHandshakeFailure(new SocketException((int)SocketError.Shutdown)).Should().BeTrue();
        SshSession.IsHandshakeFailure(new IOException("broken pipe")).Should().BeTrue();

        SshSession.IsHandshakeFailure(new SshAuthenticationException("denied")).Should().BeFalse();
        SshSession.IsHandshakeFailure(new HostKeyRejectedException("declined")).Should().BeFalse();
        SshSession.IsHandshakeFailure(new InvalidOperationException()).Should().BeFalse();
    }

    /// <summary>
    /// Issue #566: the handshake's timeout runs while the "Host key changed" dialog is open. An answer after it,
    /// that trusts the key, has to connect all the same, without asking again.
    /// </summary>
    [Fact]
    public async Task AKeyTrustedAfterTheHandshakeTimedOut_StillConnects_WithoutAskingAgain()
    {
        await using var server = await FakeSshServer.StartAsync(TestContext.Current.CancellationToken);
        var policy = new SlowHostKeyPolicy(TestAnswerDelay, HostKeyDecision.Trust);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        await using var session = await ConnectAsync(server, server.Port, policy, cts.Token,
            handshakeTimeout: TestHandshakeTimeout);

        session.State.Should().Be(SessionState.Connected);
        session.FileTransfer.Should().NotBeNull();
        policy.Asked.Should().Be(1, "the retry takes the key that was trusted, and neither it nor SFTP asks again");
    }

    /// <summary>A key declined after the handshake timed out is still reported as a declined key, not as a timeout.</summary>
    [Fact]
    public async Task AKeyDeclinedAfterTheHandshakeTimedOut_IsReportedAsDeclined()
    {
        await using var server = await FakeSshServer.StartAsync(TestContext.Current.CancellationToken);
        var policy = new SlowHostKeyPolicy(TestAnswerDelay, HostKeyDecision.Reject);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var act = async () => await ConnectAsync(server, server.Port, policy, cts.Token,
            handshakeTimeout: TestHandshakeTimeout);

        var failure = (await act.Should().ThrowAsync<SshConnectException>()).Which;
        failure.InnerException.Should().BeOfType<HostKeyRejectedException>();
        policy.Asked.Should().Be(1);
    }

    /// <summary>
    /// With no key on record the server's Ed25519 key is presented, as SSH.NET lists that type first. With its
    /// RSA key on record, under the name an earlier version used, the RSA key has to be.
    /// </summary>
    [Theory]
    [InlineData(null, "ssh-ed25519", "ed25519")]
    [InlineData("rsa-sha2-256", "ssh-rsa", "rsa")]
    public async Task AServerWithSeveralHostKeys_IsAskedForTheTrustedType_AndItsSha256IsWhatsJudged(
        string? trusted, string presentedType, string keygenType)
    {
        await using var server = await FakeSshServer.StartWithHostKeysAsync(["ed25519", "rsa"], TestContext.Current.CancellationToken);
        var policy = new RecordingHostKeyPolicy(trusted is null ? [] : [trusted]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var session = await ConnectAsync(server, server.Port, policy, cts.Token);

        session.FileTransfer.Should().NotBeNull("SFTP reaches the same server, so it gets the same key");
        var key = policy.Evaluated.Should().ContainSingle("SFTP mustn't ask about the key again").Which;
        key.Algorithm.Should().Be(presentedType);
        key.FingerprintSha256.Should().Be(server.HostKeySha256(keygenType));
    }

    /// <summary>
    /// Issue #433: the SFTP connection accepted any key. The impostor takes the same client key, so SFTP would
    /// work against it if its host key weren't checked.
    /// </summary>
    [Fact]
    public async Task SftpReachingAServerWithAnotherHostKey_IsRefused_AndTheShellStays()
    {
        await using var server = await FakeSshServer.StartAsync(TestContext.Current.CancellationToken);
        await using var impostor = await FakeSshServer.StartImpostorAsync(server, TestContext.Current.CancellationToken);
        using var forwarder = new SplitForwarder(first: server.Port, later: impostor.Port);
        var policy = new RecordingHostKeyPolicy();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await using var session = await ConnectAsync(server, forwarder.Port, policy, cts.Token);

        forwarder.Connections.Should().Be(2, "the shell connects, then SFTP");
        session.State.Should().Be(SessionState.Connected);
        session.FileTransfer.Should().BeNull();
        session.FileTransferUnavailableReason.Should().Be(SshSession.SftpHostKeyMismatchReason);
        policy.Evaluated.Should().ContainSingle();
    }

    /// <summary>Sends the first connection it gets to one port and every later one to another.</summary>
    private sealed class SplitForwarder : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly System.Collections.Concurrent.ConcurrentBag<TcpClient> _sockets = [];
        private int _connections;

        public SplitForwarder(int first, int later)
        {
            _listener.Start();
            _ = AcceptAsync(first, later);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Connections => Volatile.Read(ref _connections);

        private async Task AcceptAsync(int first, int later)
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    var server = new TcpClient();
                    _sockets.Add(client);
                    _sockets.Add(server);
                    var target = Interlocked.Increment(ref _connections) == 1 ? first : later;
                    await server.ConnectAsync(IPAddress.Loopback, target).ConfigureAwait(false);
                    _ = PumpAsync(client, server);
                    _ = PumpAsync(server, client);
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Disposed.
            }
        }

        private static async Task PumpAsync(TcpClient from, TcpClient to)
        {
            try { await from.GetStream().CopyToAsync(to.GetStream()).ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
            finally { to.Close(); }
        }

        public void Dispose()
        {
            _listener.Stop();
            foreach (var socket in _sockets)
                socket.Dispose();
        }
    }
}
