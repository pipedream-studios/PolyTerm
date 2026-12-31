using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Renci.SshNet;
using Renci.SshNet.Common;
using PolyTerm.Engine;
using PolyTerm.Protocols.Ssh.X11;
using Xunit;

namespace PolyTerm.Protocols.Ssh.Tests;

/// <summary>
/// Covers asking a server that doesn't support X11 forwarding for it (<see cref="SshX11ShellChannel"/>). Shell
/// output through that channel isn't covered: it works, but crashed the test host process when tried in a
/// test, and the cause wasn't found. <see cref="SshX11InboundBridgeTests"/> covers the other direction
/// (<see cref="X11Forwarder"/>).
/// </summary>
public sealed class SshX11Tests
{
    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    /// <summary>
    /// Windows' own sshd accepts <c>X11Forwarding yes</c> in its settings, but refuses every "x11-req". That
    /// has to give a clear exception, both from the channel and from <see cref="SshSession.ConnectAsync"/>.
    /// </summary>
    [Fact]
    public async Task SshX11ShellChannel_RequestingX11AgainstAServerThatDoesNotSupportIt_ThrowsClearly()
    {
        await using var server = await FakeSshServer.StartAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        using var client = new SshClient(new ConnectionInfo("127.0.0.1", server.Port, server.Username,
            new PrivateKeyAuthenticationMethod(server.Username, new PrivateKeyFile(server.ClientPrivateKeyPath))));
        await Task.Run(client.Connect, cts.Token);
        var session = SshNetInternals.GetSession(client)!;

        var x11 = new X11ForwardingParameters(false, "MIT-MAGIC-COOKIE-1", Encoding.ASCII.GetBytes(new string('a', 32)), 0u);

        var act = () => new SshX11ShellChannel(session, "xterm-256color", 80, 24, x11);
        act.Should().Throw<SshException>().WithMessage("*X11*");
    }

    [Fact]
    public async Task SshSession_ConnectAsync_WithX11ForwardingEnabled_AgainstAServerThatDoesNotSupportIt_FailsCleanly()
    {
        await using var server = await FakeSshServer.StartAsync(TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var profile = new ConnectionProfile
        {
            Name = "fake-ssh-x11", ProtocolId = "ssh", Host = "127.0.0.1", Port = server.Port,
            Settings = new Dictionary<string, JsonElement>
            {
                ["privateKeyPath"] = JsonSerializer.SerializeToElement(server.ClientPrivateKeyPath),
                ["x11Forwarding"]  = JsonSerializer.SerializeToElement(true),
            },
        };
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
        };
        var session = new SshSession(ctx, NullLogger<SshSession>.Instance, NullBundledX11ServerProvider.Instance);

        var act = async () => await session.ConnectAsync(cts.Token);
        await act.Should().ThrowAsync<Exception>();
        session.State.Should().Be(SessionState.Faulted);
    }
}
