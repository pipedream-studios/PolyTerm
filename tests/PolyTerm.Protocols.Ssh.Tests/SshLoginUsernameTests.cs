using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Which username <see cref="SshSession"/> signs in with (issue #347). It's settled before the socket
/// opens, so these connect to a port nothing is listening on and need no SSH server.
/// </summary>
public sealed class SshLoginUsernameTests
{
    private sealed class UnusedHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            throw new InvalidOperationException("The connection is refused before a host key is offered.");
    }

    [Theory]
    [InlineData("from-profile", "from-credential", "from-profile")]
    [InlineData(null, "from-credential", "from-credential")]
    [InlineData(null, "", null)]
    [InlineData(null, null, null)]
    public async Task ConnectAsync_PicksTheUsername_FromProfileThenCredentialThenOsUser(
        string? profileUsername, string? credentialUsername, string? expected)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();

        var settings = new Dictionary<string, JsonElement>();
        if (profileUsername is not null) settings["username"] = JsonSerializer.SerializeToElement(profileUsername);
        using var credential = new CredentialMaterial { Username = credentialUsername, Secret = "not-a-real-password"u8.ToArray() };
        await using var session = new SshSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile { Name = "ssh-username", ProtocolId = "ssh", Host = "127.0.0.1", Port = port, Settings = settings },
            Credential = credential,
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connect = () => session.ConnectAsync(timeout.Token);
        await connect.Should().ThrowAsync<SshConnectException>();

        session.LoginUsername.Should().Be(expected ?? Environment.UserName);
    }

    [Theory]
    [InlineData("alice", "alice")]
    [InlineData(null, null)]
    public async Task ConnectAsync_WithNoAuthMethod_ThrowsMissingCredentialFailure_InsteadOfSshNetParameterError(
        string? profileUsername, string? expectedPromptUsername)
    {
        var settings = new Dictionary<string, JsonElement>();
        if (profileUsername is not null) settings["username"] = JsonSerializer.SerializeToElement(profileUsername);
        await using var session = new SshSession(new SessionContext
        {
            SessionId     = Guid.NewGuid(),
            Profile       = new ConnectionProfile { Name = "ssh-quick", ProtocolId = "ssh", Host = "127.0.0.1", Port = 22, Settings = settings },
            Credential    = null,
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        }, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance)
        {
            UserKeys = new SshUserKeys(agent: null, keyDirectory: Path.Combine(Path.GetTempPath(), $"polyterm-no-keys-{Guid.NewGuid():N}")),
        };

        var act = () => session.ConnectAsync(TestContext.Current.CancellationToken);
        var ex = (await act.Should().ThrowAsync<CredentialFailureException>()).Which;

        ex.Failure.Should().Be(CredentialFailure.Missing);
        ex.Message.Should().Be(SshSession.NothingToSignInWith);
        ex.Username.Should().Be(expectedPromptUsername);
        ex.PasswordOnly.Should().BeFalse();
        ex.SupportsDomain.Should().BeFalse();
    }
}
