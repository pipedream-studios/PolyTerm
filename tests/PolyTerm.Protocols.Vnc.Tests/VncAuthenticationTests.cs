using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.Vnc.Tests;

/// <summary>
/// VNC connect-time authentication failures and success against a real RFB 3.8 handshake (issue #556).
/// </summary>
public sealed class VncAuthenticationTests
{
    private const string ServerPassword = "secret!";

    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    private static VncSession CreateSession(int port, string? password)
    {
        var profile = new ConnectionProfile
        {
            Name       = "fake-vnc",
            ProtocolId = "vnc",
            Host       = "127.0.0.1",
            Port       = port,
        };
        var ctx = new SessionContext
        {
            SessionId     = Guid.NewGuid(),
            Profile       = profile,
            Credential    = password is null ? null : new CredentialMaterial { Secret = Encoding.UTF8.GetBytes(password) },
            HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
        };
        return new VncSession(ctx, NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task PasswordlessServer_WithNoCredential_ConnectsWithoutPrompting()
    {
        await using var server = new FakeRfbServer(2, 2, (1, 2, 3));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        server.Start(cts.Token);

        await using var session = CreateSession(server.Port, password: null);
        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.State.Should().Be(SessionState.Connected);
    }

    [Fact]
    public async Task PasswordProtectedServer_WithNoCredential_ThrowsMissingPasswordOnly_WithoutSendingAnEmptyPassword()
    {
        await using var server = new FakeRfbServer(2, 2, (1, 2, 3)) { RequiredPassword = ServerPassword };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        server.Start(cts.Token);

        await using var session = CreateSession(server.Port, password: null);
        var act = () => session.ConnectAsync(TestContext.Current.CancellationToken);

        var ex = (await act.Should().ThrowAsync<CredentialFailureException>()).Which;
        ex.Failure.Should().Be(CredentialFailure.Missing);
        ex.PasswordOnly.Should().BeTrue();
        ex.SupportsDomain.Should().BeFalse();
        ex.Message.Should().Be("The server needs a password before it will connect.");
        server.ChallengeResponseReceived.Should().BeFalse("no empty password should be sent to the server");
    }

    [Fact]
    public async Task PasswordProtectedServer_WithWrongPassword_ThrowsRejectedPasswordOnly()
    {
        await using var server = new FakeRfbServer(2, 2, (1, 2, 3)) { RequiredPassword = ServerPassword };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        server.Start(cts.Token);

        await using var session = CreateSession(server.Port, password: "wrong");
        var act = () => session.ConnectAsync(TestContext.Current.CancellationToken);

        var ex = (await act.Should().ThrowAsync<CredentialFailureException>()).Which;
        ex.Failure.Should().Be(CredentialFailure.Rejected);
        ex.PasswordOnly.Should().BeTrue();
        ex.SupportsDomain.Should().BeFalse();
        ex.Message.Should().Be("The server rejected the password.");
        server.ChallengeResponseReceived.Should().BeTrue();
    }

    [Fact]
    public async Task PasswordProtectedServer_WithRightPassword_Connects()
    {
        await using var server = new FakeRfbServer(2, 2, (1, 2, 3)) { RequiredPassword = ServerPassword };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        server.Start(cts.Token);

        await using var session = CreateSession(server.Port, password: ServerPassword);
        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.State.Should().Be(SessionState.Connected);
        server.ChallengeResponseReceived.Should().BeTrue();
    }
}
