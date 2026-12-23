using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// Covers <see cref="LocalHttpListener"/>'s port-conflict retry (issue #702) directly and through
/// the two shared fake vault servers that build on it.
/// </summary>
public sealed class LocalHttpListenerTests
{
    [Fact]
    public void Start_UsesAnotherPort_WhenEarlierPortsAreTaken()
    {
        using var taken1 = LocalHttpListener.Start(out var takenPort1);
        using var taken2 = LocalHttpListener.Start(out var takenPort2);
        var queued = new Queue<int>([takenPort1, takenPort2]);
        var attempts = 0;

        using var listener = LocalHttpListener.Start(out var port, pickPort: () =>
        {
            attempts++;
            return queued.TryDequeue(out var next) ? next : LocalHttpListener.GetFreeTcpPort();
        });

        listener.IsListening.Should().BeTrue();
        port.Should().NotBe(takenPort1).And.NotBe(takenPort2);
        attempts.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public void Start_ThrowsHttpListenerException_WhenEveryAttemptPortIsTaken()
    {
        using var taken = LocalHttpListener.Start(out var takenPort);
        var attempts = 0;

        var act = () => LocalHttpListener.Start(out _, pickPort: () =>
        {
            attempts++;
            return takenPort;
        }, maxAttempts: 3);

        act.Should().Throw<HttpListenerException>();
        attempts.Should().Be(3);
    }

    [Fact]
    public async Task FakeKeePassRpcServer_StartsOnAnotherPort_WhenFirstPortIsTaken()
    {
        using var taken = new FakeKeePassRpcServer("FIRST-CODE");
        var queued = new Queue<int>([taken.Port]);

        using var server = new FakeKeePassRpcServer("SECOND-CODE",
            pickPort: () => queued.TryDequeue(out var next) ? next : LocalHttpListener.GetFreeTcpPort());

        server.Port.Should().NotBe(taken.Port);

        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var result = await client.CompletePairingAsync(pending, "SECOND-CODE", TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue("the fake server should be serving on the fallback port");
    }

    [Fact]
    public async Task FakeVaultwardenServer_StartsOnAnotherPort_WhenFirstPortIsTaken()
    {
        using var taken = new FakeVaultwardenServer();
        var queued = new Queue<int>([taken.Port]);

        using var server = new FakeVaultwardenServer(
            pickPort: () => queued.TryDequeue(out var next) ? next : LocalHttpListener.GetFreeTcpPort());
        server.AddAccount("test@example.com", "correct horse battery staple");

        server.Port.Should().NotBe(taken.Port);
        server.BaseUrl.Should().NotBe(taken.BaseUrl);

        using var client = new BitwardenApiClient(
            new BitwardenProviderOptions { BaseUrl = server.BaseUrl },
            new OsKeychainProvider(NullLogger<OsKeychainProvider>.Instance),
            NullLogger<BitwardenApiClient>.Instance);
        var result = await client.LoginAsync("test@example.com", "correct horse battery staple", null, TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue("the fake server should be serving on the fallback port");
    }
}
