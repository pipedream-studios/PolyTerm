using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;
using static PolyTerm.Protocols.RdpFreerdp.Tests.RdpStandInServer;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// That a server's certificate reaches <see cref="IHostKeyPolicy"/>, that its answer is obeyed, and that
/// there's no way round it (issue #350). These drive the real shim against stand-in servers on loopback.
/// </summary>
public sealed class RdpCertificateCheckTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private const byte NlaMessageStart = 0x30;

    [Fact]
    public async Task ThePolicyIsGivenTheServersCertificate()
    {
        SkipIfNoShim();
        using var certificate = CreateCertificate();
        var policy = new RecordingPolicy(HostKeyDecision.Reject);

        var result = await ConnectAsync(certificate, policy);

        var key = policy.Keys.Should().ContainSingle().Subject;
        key.Host.Should().Be("127.0.0.1");
        key.Port.Should().Be(result.Port);
        key.Algorithm.Should().Be(HostKeyInfo.TlsCertificateAlgorithm);
        key.FingerprintSha256.Should().Be(Convert.ToBase64String(SHA256.HashData(certificate.RawData)));
        key.KeyBytes.Should().Equal(certificate.RawData);
        key.IsSystemTrusted.Should().BeFalse("it's self-signed");
    }

    /// <summary>NLA is where the password would go, so nothing of it may be sent.</summary>
    [Theory]
    [InlineData(HostKeyDecision.Reject)]
    [InlineData(HostKeyDecision.Prompt)] // what a policy with nobody to ask answers
    public async Task AnUntrustedCertificate_EndsTheConnectBeforeAnyCredentialsAreSent(HostKeyDecision decision)
    {
        SkipIfNoShim();
        using var certificate = CreateCertificate();

        var result = await ConnectAsync(certificate, new RecordingPolicy(decision));

        result.Sent.Take(1).Should().NotEqual([NlaMessageStart]);
        result.Error.Should().BeOfType<HostKeyRejectedException>().Which.Message.Should()
            .Contain($"127.0.0.1:{result.Port}").And.Contain($"hostkeys forget 127.0.0.1 --port {result.Port}");
    }

    [Fact]
    public async Task ATrustedCertificate_LetsTheConnectCarryOn()
    {
        SkipIfNoShim();
        using var certificate = CreateCertificate();

        var result = await ConnectAsync(certificate, new RecordingPolicy(HostKeyDecision.Trust));

        result.Sent.Take(1).Should().Equal([NlaMessageStart]);
    }

    [Fact]
    public async Task APolicyThatThrows_EndsTheConnectAndSaysWhy()
    {
        SkipIfNoShim();
        using var certificate = CreateCertificate();
        var policy = new RecordingPolicy((_, _) => throw new IOException("the store is broken"));

        var result = await ConnectAsync(certificate, policy);

        result.Sent.Take(1).Should().NotEqual([NlaMessageStart]);
        result.Error.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .Be("The server's certificate couldn't be checked: the store is broken");
    }

    /// <summary>The policy may be waiting for the user, who gets longer than a server would.</summary>
    [Fact]
    public async Task TheConnectTimeout_WaitsWhileThePolicyDecides()
    {
        SkipIfNoShim();
        using var certificate = CreateCertificate();
        var connectTimeout = TimeSpan.FromSeconds(2);
        var policy = new RecordingPolicy(async (_, ct) =>
        {
            await Task.Delay(connectTimeout * 2, ct);
            return HostKeyDecision.Trust;
        });

        var result = await ConnectAsync(certificate, policy, connectTimeout);

        // Had the timeout run out, the question would have been withdrawn and nothing sent. The error it ends with
        // says nothing about that: once the server hangs up, FreeRDP tries again, and Windows takes about 2 seconds
        // to refuse that, by which time the timeout that starts after the answer has run out (issue #810).
        result.Sent.Take(1).Should().Equal([NlaMessageStart]);
    }

    /// <summary>Cancelling has to reach the policy, which closes its dialog, or the connection is never freed.</summary>
    [Fact]
    public async Task CancellingWhileThePolicyDecides_WithdrawsTheQuestionAndFreesTheConnection()
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        using var certificate = CreateCertificate();
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var withdrawn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = new RecordingPolicy(async (_, policyToken) =>
        {
            asked.SetResult();
            using var registration = policyToken.Register(() => withdrawn.TrySetResult());
            await withdrawn.Task;
            return HostKeyDecision.Reject;
        });

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeTlsAsync(listener, certificate, ct);
        var channel = new RdpFreerdpFramebufferChannel(); // not disposed: the cancelled connect has to do it
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connect = ConnectAsync(channel, Port(listener), policy, cancel.Token);

        await asked.Task.WaitAsync(Timeout, ct);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connect.WaitAsync(Timeout, ct));
        await withdrawn.Task.WaitAsync(Timeout, ct);
        await channel.Released.WaitAsync(Timeout, ct);
        byte[] sent;
        try
        {
            sent = await server.WaitAsync(Timeout, ct);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            // FreeRDP says goodbye to a cancelled connect without encrypting it. A server that is still finishing
            // its handshake can't read that as TLS (issue #756).
            sent = [];
        }
        sent.Take(1).Should().NotEqual([NlaMessageStart]);
    }

    /// <summary>
    /// Standard RDP security has no TLS, so there'd be no certificate to ask about. A server that isn't
    /// playing fair picks it whether or not the client offered it.
    /// </summary>
    [Theory]
    [InlineData(true)]  // says it picks standard security
    [InlineData(false)] // leaves the negotiation out altogether, which means the same
    public async Task LegacyStandardSecurity_IsRefused_EvenWhenTheServerInsists(bool negotiates)
    {
        SkipIfNoShim();
        var ct = TestContext.Current.CancellationToken;
        var policy = new RecordingPolicy(HostKeyDecision.Trust);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = Port(listener);

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(ct);
            listener.Stop(); // so that FreeRDP's retry is refused rather than left waiting
            var stream = client.GetStream();
            await ReadConnectionRequestAsync(stream, ct);
            if (negotiates)
                await ConfirmAsync(stream, SecurityProtocol.Rdp, ct);
            else
                await stream.WriteAsync(new byte[] { 0x03, 0x00, 0x00, 0x0B, 0x06, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00 }, ct);
            return await ReadStartAsync(stream, ct);
        }, ct);

        using var channel = new RdpFreerdpFramebufferChannel();
        var connect = ConnectAsync(channel, port, policy, ct);

        var sent = await server.WaitAsync(Timeout, ct);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => connect.WaitAsync(Timeout, ct));

        // Past the TPKT length and X.224 data header is where an MCS Connect Initial would start.
        sent.Skip(7).Take(2).Should().NotEqual([0x7F, 0x65]);
        error.Should().BeOfType<InvalidOperationException>();
        policy.Keys.Should().BeEmpty();
    }

    private static int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

    private static Task ConnectAsync(RdpFreerdpFramebufferChannel channel, int port, IHostKeyPolicy policy,
        CancellationToken ct) =>
        channel.ConnectAsync("127.0.0.1", port, "someone", "not-a-real-password", domain: null, 1024, 768, [],
            shareClipboard: false, policy, ct);

    /// <summary>
    /// Connects to a stand-in server that picks NLA and presents <paramref name="certificate"/>. Returns what
    /// the client sent after the TLS handshake (none if nothing more) and the error the connect ended with:
    /// it always fails, as the server goes no further.
    /// </summary>
    private static async Task<(byte[] Sent, Exception Error, int Port)> ConnectAsync(
        X509Certificate2 certificate, IHostKeyPolicy policy, TimeSpan? connectTimeout = null)
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = Port(listener);
        var server = ServeTlsAsync(listener, certificate, ct);

        using var channel = new RdpFreerdpFramebufferChannel(connectTimeout: connectTimeout);
        var connect = ConnectAsync(channel, port, policy, ct);

        var sent = await server.WaitAsync(Timeout, ct);
        var error = await Assert.ThrowsAnyAsync<Exception>(() => connect.WaitAsync(Timeout, ct));
        return (sent, error, port);
    }

    private static async Task<byte[]> ServeTlsAsync(TcpListener listener, X509Certificate2 certificate,
        CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        listener.Stop();
        var stream = client.GetStream();
        await ReadConnectionRequestAsync(stream, ct);
        await ConfirmAsync(stream, SecurityProtocol.Nla, ct);
        await using var tls = await StartTlsAsync(stream, certificate, ct);
        return await ReadStartAsync(tls, ct);
    }

    private static async Task<byte[]> ReadStartAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[9];
        try
        {
            var read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct)
                .AsTask().WaitAsync(Timeout, ct);
            return buffer[..read];
        }
        catch (IOException)
        {
            return []; // the client reset the connection
        }
    }

    private sealed class RecordingPolicy(Func<HostKeyInfo, CancellationToken, Task<HostKeyDecision>> decide)
        : IHostKeyPolicy
    {
        public RecordingPolicy(HostKeyDecision decision)
            : this((_, _) => Task.FromResult(decision))
        {
        }

        public List<HostKeyInfo> Keys { get; } = [];

        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default)
        {
            Keys.Add(key);
            return decide(key, ct);
        }
    }
}
