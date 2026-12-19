using System.Net;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine.Credentials;
using PolyTerm.Engine.Storage;
using PolyTerm.TestSupport;
using Xunit;

namespace PolyTerm.Engine.Tests.Credentials;

/// <summary>
/// Drives <see cref="KeePassRpcClient"/> against a real local WebSocket server (a hand-rolled fake
/// KeePassRPC, not a mock) — matching this repo's general testing convention (see
/// <c>BitwardenApiClientTests</c>' real-<c>HttpListener</c>-backed fake). The fake server independently
/// implements the SRP-6 handshake and encrypted JSON-RPC envelope over its own connection state (mirroring
/// real KeePassRPC's per-connection <c>KeePassRPCClientConnection</c> object), reusing only the
/// protocol-constant crypto primitives from <see cref="KeePassRpcClient"/> itself (SRP group parameters,
/// hash/hex-format helpers, the Rijndael+SHA1-MAC envelope) via <c>InternalsVisibleTo</c> — those are
/// fixed by the real KeePassRPC protocol, not implementation choices, so both sides being built on them
/// is expected, not test-against-itself. What this genuinely exercises independently is the message
/// *sequence* and JSON *shapes* at each stage. What it can't substitute for: whether this wire format
/// (verified against <c>kee-org/keepassrpc</c>'s C# source — see issue #120's plan) matches a real,
/// running KeePass2+KeePassRPC installation.
/// </summary>
public sealed class KeePassRpcClientTests
{
    private const string PairingCode = "TESTCODE1234";

    [Fact]
    public async Task Pairing_WithCorrectCode_Succeeds_AndDerivesAWorkingSharedKey()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var result = await client.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);

        result.Success.Should().BeTrue();
        result.SharedKeyHex.Should().NotBeNullOrEmpty();
        server.PairedClientId.Should().Be("PolyTerm");
        server.PairedSharedKeyHex.Should().Be(result.SharedKeyHex);
    }

    [Fact]
    public async Task Pairing_WithWrongCode_Fails_AndDoesNotPersistAnything()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var result = await client.CompletePairingAsync(pending, "totally wrong code", TestContext.Current.CancellationToken);

        result.Success.Should().BeFalse();
        result.SharedKeyHex.Should().BeNull();
        result.ErrorMessage.Should().StartWith("The code was probably wrong", "KeePassRPC answers a wrong code with AUTH_FAILED, sent as the enum's name");
        server.PairedClientId.Should().BeNull("a failed proof must not leave the server thinking pairing succeeded");
    }

    [Fact]
    public async Task Pairing_ExplainsTheSecurityLevel_WhenKeePassRequiresAHigherOne()
    {
        // KeePassRPC checks every setup message's securityLevel against KeePassRPC.SecurityLevelClientMinimum.
        using var server = new FakeKeePassRpcServer(PairingCode) { MinimumSecurityLevel = 3 };
        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        var act = async () => await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<KeePassRpcException>()).Which.Message.Should().Contain("higher security level").And.Contain("set to 3");
    }

    [Fact]
    public async Task Authenticate_WithThePersistedKeyFromPairing_Succeeds_OnABrandNewConnection()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        string sharedKeyHex;
        await using (var pairingClient = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance))
        {
            await pairingClient.ConnectAsync(TestContext.Current.CancellationToken);
            var pending = await pairingClient.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
            var result = await pairingClient.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);
            sharedKeyHex = result.SharedKeyHex!;
        }

        // A fresh connection, exactly as a later app launch would do it - re-auth must not need the
        // pairing code again, only the shared key persisted from the first pairing.
        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var authorised = await client.AuthenticateAsync("PolyTerm", sharedKeyHex, TestContext.Current.CancellationToken);

        authorised.Should().BeTrue();
    }

    [Fact]
    public async Task Authenticate_WithAWrongKey_Fails()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await using (var pairingClient = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance))
        {
            await pairingClient.ConnectAsync(TestContext.Current.CancellationToken);
            var pending = await pairingClient.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
            await pairingClient.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);
        }

        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var authorised = await client.AuthenticateAsync("PolyTerm", new string('0', 64), TestContext.Current.CancellationToken);

        authorised.Should().BeFalse();
    }

    [Fact]
    public async Task BrowseAllEntriesAsync_ReturnsEveryEntryTheFakeServerHolds()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        server.Entries.Add(("uuid-1", "GitHub", "octocat", "hunter2"));
        server.Entries.Add(("uuid-2", "No Password Entry", "someone", null));

        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var pairResult = await client.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);

        var entries = await client.BrowseAllEntriesAsync(pairResult.SharedKeyHex!, TestContext.Current.CancellationToken);

        entries.Should().HaveCount(2);
        entries.Should().ContainSingle(e => e.Uuid == "uuid-1" && e.Title == "GitHub" && e.Username == "octocat");
        entries.Should().ContainSingle(e => e.Uuid == "uuid-2" && e.Username == "someone");
    }

    [Fact]
    public async Task ResolveEntryAsync_ReturnsTheUsernameAndPassword_ForAMatchingUuid()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        server.Entries.Add(("uuid-1", "GitHub", "octocat", "hunter2"));

        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var pairResult = await client.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);

        var resolved = await client.ResolveEntryAsync(pairResult.SharedKeyHex!, "uuid-1", TestContext.Current.CancellationToken);

        resolved.Should().NotBeNull();
        resolved!.Value.Username.Should().Be("octocat");
        resolved.Value.Password.Should().Be("hunter2");
    }

    [Fact]
    public async Task ResolveEntryAsync_ReturnsNull_ForAnUnknownUuid()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        server.Entries.Add(("uuid-1", "GitHub", "octocat", "hunter2"));

        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var pairResult = await client.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);

        var resolved = await client.ResolveEntryAsync(pairResult.SharedKeyHex!, "no-such-uuid", TestContext.Current.CancellationToken);

        resolved.Should().BeNull();
    }

    [Fact]
    public async Task BeginPairingAsync_ThrowsOriginNotPermitted_WhenKeePassClosesTheConnectionInsteadOfAnswering()
    {
        // Real KeePassRPC (issue #497): the socket opens from any origin; the first message from one it doesn't permit is answered by closing it.
        using var server = new FakeKeePassRpcServer(PairingCode) { RejectOrigin = true };
        await using var client = new KeePassRpcClient(server.Port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        var act = async () => await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<KeePassOriginNotPermittedException>();
    }

    [Fact]
    public async Task ConnectAsync_Throws_WhenNothingIsListening()
    {
        await using var client = new KeePassRpcClient(GetFreeTcpPort(), NullLogger<KeePassRpcClient>.Instance);

        var act = async () => await client.ConnectAsync(TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<WebSocketException>();
    }

    [Fact]
    public void PermittedOriginsConfigItem_KeepsTheBrowserOrigins_AndAddsPolyTerm_WithoutSpacesOrQuotes()
    {
        var item = System.Xml.Linq.XElement.Parse(KeePassRpcClient.PermittedOriginsConfigItem);

        item.Name.LocalName.Should().Be("Item");
        item.Element("Key")!.Value.Should().Be("KeePassRPC.webSocket.permittedOrigins");
        var value = item.Element("Value")!.Value;
        value.Should().Be("resource://gre-resources,ms-browser-extension://,safari-web-extension://,moz-extension://,chrome-extension://,polyterm://",
            "KeePassRPC splits the value on commas without trimming, and setting it replaces its browser defaults");
        KeePassRpcClient.OriginHeaderValue.Should().StartWith(KeePassRpcClient.PermittedOriginPrefix, "KeePassRPC matches origins by prefix");
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// <see cref="KeePassStatusChecker"/> against the same fake KeePassRPC (issue #487): each state the status bar's
/// vault item can show for KeePass. In this file because the fake is file-scoped.
/// </summary>
public sealed class KeePassStatusCheckerTests : IDisposable
{
    private const string PairingCode = "TESTCODE1234";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-{Guid.NewGuid():N}.db");
    private readonly KeePassPairingStore _store;
    private readonly KeePassStatusChecker _checker;

    public KeePassStatusCheckerTests()
    {
        _store = new KeePassPairingStore(_dbPath, NullLogger<KeePassPairingStore>.Instance);
        _checker = new KeePassStatusChecker(_store, NullLogger<KeePassRpcClient>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private Task PairAsync(int port) => PairAsync(_store, port);

    /// <summary>Pairs with the fake server on <paramref name="port"/> and saves the pairing in <paramref name="store"/>, as the pairing dialog does.</summary>
    internal static async Task PairAsync(KeePassPairingStore store, int port)
    {
        await using var client = new KeePassRpcClient(port, NullLogger<KeePassRpcClient>.Instance);
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        var pending = await client.BeginPairingAsync("PolyTerm", "PolyTerm", "test client", TestContext.Current.CancellationToken);
        var result = await client.CompletePairingAsync(pending, PairingCode, TestContext.Current.CancellationToken);
        await store.SaveAsync(new KeePassPairingRecord("PolyTerm", result.SharedKeyHex!, DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task NotPaired_WhenNoPairingIsSaved_WithoutConnecting()
    {
        var status = await _checker.CheckAsync(FreeTcpPort(), TestContext.Current.CancellationToken);

        status.State.Should().Be(KeePassConnectionState.NotPaired);
    }

    [Fact]
    public async Task NotRunning_WhenNothingListensOnThePort()
    {
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", "00", DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        var port = FreeTcpPort();

        var status = await _checker.CheckAsync(port, TestContext.Current.CancellationToken);

        status.State.Should().Be(KeePassConnectionState.NotRunning);
        status.Port.Should().Be(port);
        status.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task PairingRejected_WhenTheSavedKeyNoLongerMatches()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await PairAsync(server.Port);
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", new string('a', 64), DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        var status = await _checker.CheckAsync(server.Port, TestContext.Current.CancellationToken);

        status.State.Should().Be(KeePassConnectionState.PairingRejected);
    }

    [Fact]
    public async Task DatabaseLocked_WhenKeePassHasNoOpenDatabase()
    {
        using var server = new FakeKeePassRpcServer(PairingCode) { DatabaseName = "" };
        await PairAsync(server.Port);

        var status = await _checker.CheckAsync(server.Port, TestContext.Current.CancellationToken);

        status.State.Should().Be(KeePassConnectionState.DatabaseLocked);
    }

    [Fact]
    public async Task Connected_WithTheOpenDatabasesName()
    {
        using var server = new FakeKeePassRpcServer(PairingCode) { DatabaseName = "Work" };
        await PairAsync(server.Port);

        var status = await _checker.CheckAsync(server.Port, TestContext.Current.CancellationToken);

        status.Should().Be(new KeePassStatus(KeePassConnectionState.Connected, server.Port, "Work"));
    }

    internal static int FreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// <see cref="KeePassProvider.ResolveAsync"/> against the same fake KeePassRPC: each way KeePass can't supply a
/// credential says which, so a connect can offer the right fix (issue #490).
/// </summary>
public sealed class KeePassProviderResolveTests : IDisposable
{
    private const string PairingCode = "TESTCODE1234";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"polyterm-test-{Guid.NewGuid():N}.db");
    private readonly KeePassPairingStore _store;

    public KeePassProviderResolveTests() =>
        _store = new KeePassPairingStore(_dbPath, NullLogger<KeePassPairingStore>.Instance);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private KeePassProvider Provider(int port) => new(new KeePassProviderOptions { KeePassRpcPort = port }, _store,
        NullLogger<KeePassProvider>.Instance, NullLogger<KeePassRpcClient>.Instance);

    private static readonly CredentialReference Reference = new() { ProviderId = KeePassProvider.Id, ItemRef = "entry-1" };

    private async Task<VaultUnavailableException> ResolveFailsAsync(int port) =>
        (await Provider(port).Invoking(p => p.ResolveAsync(Reference, TestContext.Current.CancellationToken))
            .Should().ThrowAsync<VaultUnavailableException>()).Which;

    [Fact]
    public async Task NotPaired_WhenNoPairingIsSaved()
    {
        var ex = await ResolveFailsAsync(KeePassStatusCheckerTests.FreeTcpPort());

        ex.Problem.Should().Be(VaultProblem.NotPaired);
        ex.Message.Should().Be("KeePass is not paired — pair with KeePass in Vault Settings first.", "the message is unchanged");
    }

    [Fact]
    public async Task NotRunning_WhenNothingListensOnThePort_NamingThePort()
    {
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", "00", DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        var port = KeePassStatusCheckerTests.FreeTcpPort();

        var ex = await ResolveFailsAsync(port);

        ex.Problem.Should().Be(VaultProblem.NotRunning);
        ex.Message.Should().Contain($"port {port}");
        ex.InnerException.Should().NotBeNull("the socket error is kept for the log");
    }

    [Fact]
    public async Task PairingRejected_WhenTheSavedKeyNoLongerMatches()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", new string('a', 64), DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        (await ResolveFailsAsync(server.Port)).Problem.Should().Be(VaultProblem.PairingRejected);
    }

    [Fact]
    public async Task DatabaseLocked_WhenKeePassHasNoOpenDatabase_RatherThanEntryNotFound()
    {
        using var server = new FakeKeePassRpcServer(PairingCode) { DatabaseName = "" };
        server.Entries.Add(("entry-1", "Server", "alice", "not-a-real-password"));
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);

        (await ResolveFailsAsync(server.Port)).Problem.Should().Be(VaultProblem.Locked);
    }

    [Fact]
    public async Task OpenDatabase_ResolvesTheEntry()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        server.Entries.Add(("entry-1", "Server", "alice", "not-a-real-password"));
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);

        using var material = await Provider(server.Port).ResolveAsync(Reference, TestContext.Current.CancellationToken);

        material.Username.Should().Be("alice");
    }

    [Fact]
    public async Task MissingEntry_IsNotAVaultProblem()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);

        var resolve = () => Provider(server.Port).ResolveAsync(Reference, TestContext.Current.CancellationToken);

        (await resolve.Should().ThrowAsync<InvalidOperationException>()).Which.Should().NotBeOfType<VaultUnavailableException>();
    }
}
