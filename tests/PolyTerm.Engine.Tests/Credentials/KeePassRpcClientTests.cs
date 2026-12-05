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

        ex.Problem.Should().Be(VaultProblem.KeePassNotPaired);
        ex.Message.Should().Be("KeePass is not paired — pair with KeePass in Vault Settings first.", "the message is unchanged");
    }

    [Fact]
    public async Task NotRunning_WhenNothingListensOnThePort_NamingThePort()
    {
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", "00", DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);
        var port = KeePassStatusCheckerTests.FreeTcpPort();

        var ex = await ResolveFailsAsync(port);

        ex.Problem.Should().Be(VaultProblem.KeePassNotRunning);
        ex.Message.Should().Contain($"port {port}");
        ex.InnerException.Should().NotBeNull("the socket error is kept for the log");
    }

    [Fact]
    public async Task PairingRejected_WhenTheSavedKeyNoLongerMatches()
    {
        using var server = new FakeKeePassRpcServer(PairingCode);
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);
        await _store.SaveAsync(new KeePassPairingRecord("PolyTerm", new string('a', 64), DateTimeOffset.UtcNow), TestContext.Current.CancellationToken);

        (await ResolveFailsAsync(server.Port)).Problem.Should().Be(VaultProblem.KeePassPairingRejected);
    }

    [Fact]
    public async Task DatabaseLocked_WhenKeePassHasNoOpenDatabase_RatherThanEntryNotFound()
    {
        using var server = new FakeKeePassRpcServer(PairingCode) { DatabaseName = "" };
        server.Entries.Add(("entry-1", "Server", "alice", "not-a-real-password"));
        await KeePassStatusCheckerTests.PairAsync(_store, server.Port);

        (await ResolveFailsAsync(server.Port)).Problem.Should().Be(VaultProblem.KeePassDatabaseLocked);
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

/// <summary>
/// Independent fake KeePassRPC server for <see cref="KeePassRpcClientTests"/> — real WebSocket transport
/// via <see cref="HttpListener"/>'s upgrade support, real SRP-6/Rijndael+SHA1-MAC crypto (reusing
/// <see cref="KeePassRpcClient"/>'s protocol-constant primitives via <c>InternalsVisibleTo</c>, not a
/// second hand-rolled implementation of the same fixed constants), independently implementing the
/// message sequence real KeePassRPC's <c>KeePassRPCClientConnection</c> drives server-side.
/// </summary>
file sealed class FakeKeePassRpcServer : IDisposable
{
    private readonly string _pairingCode;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    private const string RootGroupUuid = "root-group";
    private static readonly string[] s_keysDoNotMatch = ["Keys do not match"];
    private static readonly string[] s_storedKeyNotFound = ["Stored key not found"];

    public int Port { get; }
    public bool RejectOrigin { get; set; }
    /// <summary>KeePassRPC's <c>KeePassRPC.SecurityLevelClientMinimum</c>: 2 unless the user raised it.</summary>
    public int MinimumSecurityLevel { get; set; } = 2;
    public string? PairedClientId { get; private set; }
    public string? PairedSharedKeyHex { get; private set; }
    public List<(string Uuid, string Title, string Username, string? Password)> Entries { get; } = [];

    /// <summary>What <c>GetDatabaseName</c> answers: "" is how KeePassRPC says no database is open, or it's locked.</summary>
    public string DatabaseName { get; set; } = "Passwords";

    public FakeKeePassRpcServer(string pairingCode)
    {
        _pairingCode = pairingCode;
        Port = GetFreeTcpPort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync().WaitAsync(_cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or HttpListenerException)
            {
                return;
            }

            if (!ctx.Request.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                ctx.Response.Close();
                continue;
            }

            // Like KeePassRPC (KeePassRPCServer.InitSocket, KeePassRPCExt.MessageRPCClientConnection): any origin gets a
            // socket, but one it doesn't permit is never registered, so its first message is answered by closing it.
            var origin = ctx.Request.Headers["Origin"];
            var permitted = !RejectOrigin && !string.IsNullOrEmpty(origin) && origin.StartsWith("polyterm://", StringComparison.Ordinal);

            var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
            _ = permitted
                ? Task.Run(() => HandleConnectionAsync(wsCtx.WebSocket))
                : Task.Run(() => CloseOnFirstMessageAsync(wsCtx.WebSocket));
        }
    }

    private async Task CloseOnFirstMessageAsync(WebSocket ws)
    {
        try
        {
            await ReceiveTextAsync(ws, _cts.Token).ConfigureAwait(false);
            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client hung up first; nothing to do.
        }
    }

    private async Task HandleConnectionAsync(WebSocket ws)
    {
        // Per-connection SRP handshake state, mirroring real KeePassRPC's per-connection object.
        string? astr = null;
        BigInteger a = default, v = default, bPriv = default, bPub = default;
        string? salt = null, bstr = null, pendingClientId = null, pendingSc = null;

        try
        {
            while (ws.State == WebSocketState.Open && !_cts.IsCancellationRequested)
            {
                var messageJson = await ReceiveTextAsync(ws, _cts.Token).ConfigureAwait(false);
                if (messageJson is null) return;

                using var doc = JsonDocument.Parse(messageJson);
                var root = doc.RootElement;
                var protocol = root.GetProperty("protocol").GetString();

                if (protocol == "jsonrpc")
                {
                    await HandleJsonRpcAsync(ws, root, _cts.Token).ConfigureAwait(false);
                    continue;
                }

                if (protocol != "setup") continue;

                // Like KeePassRPCClient.KPRPCReceiveSetup: every setup message, SRP or key, must carry a securityLevel
                // at least KeePassRPC's minimum, or it's answered with AUTH_CLIENT_SECURITY_LEVEL_TOO_LOW.
                var parameters = root.TryGetProperty("srp", out var srpParams) && srpParams.ValueKind == JsonValueKind.Object
                    ? srpParams
                    : root.TryGetProperty("key", out var keyParams) && keyParams.ValueKind == JsonValueKind.Object ? keyParams : default;
                var level = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("securityLevel", out var levelEl)
                    && levelEl.ValueKind == JsonValueKind.Number ? levelEl.GetInt32() : 0;
                if (level < MinimumSecurityLevel)
                {
                    await SendErrorAsync(ws, "AUTH_CLIENT_SECURITY_LEVEL_TOO_LOW", [MinimumSecurityLevel.ToString(System.Globalization.CultureInfo.InvariantCulture)]).ConfigureAwait(false);
                    continue;
                }

                if (root.TryGetProperty("srp", out var srp) && srp.ValueKind == JsonValueKind.Object
                    && srp.TryGetProperty("stage", out var stageEl))
                {
                    var stage = stageEl.GetString();
                    if (stage == "identifyToServer")
                    {
                        pendingClientId = srp.GetProperty("I").GetString();
                        astr = srp.GetProperty("A").GetString();
                        a = KeePassRpcClient.ParseKprpcHex(astr!);

                        salt = new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var x = KeePassRpcClient.HashToBigInteger(salt + _pairingCode);
                        v = BigInteger.ModPow(KeePassRpcClient.G, x, KeePassRpcClient.N);
                        bPriv = KeePassRpcClient.RandomBigInteger(32);
                        // Not reduced mod N, as in KeePassRPC's SRP.Setup.
                        bPub = KeePassRpcClient.K * v + BigInteger.ModPow(KeePassRpcClient.G, bPriv, KeePassRpcClient.N);
                        bstr = KeePassRpcClient.ToKprpcHex(bPub);

                        await SendTextAsync(ws, JsonSerializer.Serialize(new
                        {
                            protocol = "setup", version = 0,
                            srp = new { stage = "identifyToClient", s = salt, B = bstr },
                        }), _cts.Token).ConfigureAwait(false);
                    }
                    else if (stage == "proofToServer" && salt is not null)
                    {
                        var mClient = srp.GetProperty("M").GetString();
                        var u = KeePassRpcClient.HashToBigInteger(astr + bstr);
                        var avu = a * BigInteger.ModPow(v, u, KeePassRpcClient.N);
                        var s = BigInteger.ModPow(avu, bPriv, KeePassRpcClient.N);
                        var sstr = KeePassRpcClient.ToKprpcHex(s);
                        var expectedM = KeePassRpcClient.HashHex(astr + bstr + sstr);

                        if (expectedM != mClient)
                        {
                            await SendErrorAsync(ws, "AUTH_FAILED", s_keysDoNotMatch).ConfigureAwait(false);
                            continue;
                        }

                        var m2 = KeePassRpcClient.HashHex(astr + expectedM + sstr);
                        PairedClientId = pendingClientId;
                        PairedSharedKeyHex = KeePassRpcClient.HashHex(sstr);

                        await SendTextAsync(ws, JsonSerializer.Serialize(new
                        {
                            protocol = "setup", version = 0,
                            srp = new { stage = "proofToClient", M2 = m2 },
                        }), _cts.Token).ConfigureAwait(false);
                    }
                }
                else if (root.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.Object)
                {
                    if (key.TryGetProperty("username", out var userEl))
                    {
                        var username = userEl.GetString();
                        if (username != PairedClientId || PairedSharedKeyHex is null)
                        {
                            await SendErrorAsync(ws, "AUTH_FAILED", s_storedKeyNotFound).ConfigureAwait(false);
                            continue;
                        }

                        pendingSc = new BigInteger(RandomNumberGenerator.GetBytes(32), isUnsigned: true, isBigEndian: true).ToString(System.Globalization.CultureInfo.InvariantCulture);
                        await SendTextAsync(ws, JsonSerializer.Serialize(new
                        {
                            protocol = "setup", version = 0,
                            key = new { sc = pendingSc },
                        }), _cts.Token).ConfigureAwait(false);
                    }
                    else if (key.TryGetProperty("cc", out var ccEl) && key.TryGetProperty("cr", out var crEl) && pendingSc is not null)
                    {
                        var cc = ccEl.GetString();
                        var cr = crEl.GetString();
                        var expectedCr = KeePassRpcClient.HashHex("1" + PairedSharedKeyHex + pendingSc + cc);
                        if (expectedCr != cr)
                        {
                            await SendErrorAsync(ws, "AUTH_FAILED", s_keysDoNotMatch).ConfigureAwait(false);
                            continue;
                        }

                        var sr = KeePassRpcClient.HashHex("0" + PairedSharedKeyHex + pendingSc + cc);
                        await SendTextAsync(ws, JsonSerializer.Serialize(new
                        {
                            protocol = "setup", version = 0,
                            key = new { sr },
                        }), _cts.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException)
        {
            // Expected: KeePassRpcClient.DisposeAsync() deliberately Abort()s rather than performing a
            // graceful close handshake (see that method's own comment), so the server side's pending
            // ReceiveAsync routinely observes the connection disappearing mid-read - not an error.
        }
        catch (Exception ex)
        {
            // A per-connection background handler (started via Task.Run) - any *unexpected* exception
            // here would otherwise vanish silently as an unobserved task fault instead of failing the
            // test loudly.
            Console.Error.WriteLine($"[FakeKeePassRpcServer] connection handler faulted: {ex}");
        }
    }

    private async Task HandleJsonRpcAsync(WebSocket ws, JsonElement root, CancellationToken ct)
    {
        var jsonrpcEl = root.GetProperty("jsonrpc");
        var container = new KeePassRpcClient.KprpcJsonRpcContainer
        {
            Message = jsonrpcEl.GetProperty("message").GetString(),
            Iv = jsonrpcEl.GetProperty("iv").GetString(),
            Hmac = jsonrpcEl.GetProperty("hmac").GetString(),
        };

        var plaintext = KeePassRpcClient.Decrypt(container, PairedSharedKeyHex!)
            ?? throw new InvalidOperationException("Fake server could not decrypt an incoming JSON-RPC message.");

        using var reqDoc = JsonDocument.Parse(plaintext);
        var reqRoot = reqDoc.RootElement;
        var id = reqRoot.GetProperty("id").GetInt32();
        var method = reqRoot.GetProperty("method").GetString();

        // As KeePassRPC 2.0.2 sends them: Jayrock camel-cases member names and writes enums as names. A full-details
        // entry (GetAllChildEntries) has no usernameValue; the username and password are in formFieldList, as the
        // fields KeePassRPC names "KeePass username" and "KeePass password", and an empty field is left out
        // (KeePassRPCService.DTOV1.GetEntryFromPwEntry).
        object? result = method switch
        {
            "GetRoot" => new { title = "Root", uniqueID = RootGroupUuid, path = "Root" },
            "GetDatabaseName" => DatabaseName,
            "GetChildGroups" => Array.Empty<object>(),
            "GetAllChildEntries" => Entries.Select(e => new
            {
                URLs = Array.Empty<string>(),
                title = e.Title,
                uniqueID = e.Uuid,
                usernameValue = (string?)null,
                formFieldList = new[]
                {
                    string.IsNullOrEmpty(e.Username) ? null : new { name = "username", displayName = "KeePass username", value = e.Username, type = "FFTusername", id = "", page = 1 },
                    string.IsNullOrEmpty(e.Password) ? null : new { name = "password", displayName = "KeePass password", value = e.Password, type = "FFTpassword", id = "", page = 1 },
                }.Where(f => f is not null).ToArray(),
            }).ToArray(),
            _ => throw new InvalidOperationException($"Fake server has no handler for method '{method}'."),
        };

        var responseJson = JsonSerializer.Serialize(new { id, result });
        var responseContainer = KeePassRpcClient.Encrypt(responseJson, PairedSharedKeyHex!);
        await SendTextAsync(ws, JsonSerializer.Serialize(new
        {
            protocol = "jsonrpc", version = 0,
            jsonrpc = new { message = responseContainer.Message, iv = responseContainer.Iv, hmac = responseContainer.Hmac },
        }), ct).ConfigureAwait(false);
    }

    // KeePassRPC writes its error code as the ErrorCode enum's name (Jayrock exports enums as strings), not a number.
    private Task SendErrorAsync(WebSocket ws, string code, string[] messageParams) =>
        SendTextAsync(ws, JsonSerializer.Serialize(new
        {
            protocol = "setup", version = 0,
            error = new { code, messageParams },
        }), _cts.Token);

    private static async Task SendTextAsync(WebSocket ws, string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket ws, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        WebSocketReceiveResult result;
        do
        {
            result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }
        _listener.Close();
        _cts.Dispose();
    }
}
