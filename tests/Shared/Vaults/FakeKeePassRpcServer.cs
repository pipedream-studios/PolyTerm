using System.Net;
using System.Net.WebSockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.TestSupport;

/// <summary>
/// A stand-in for KeePass with the KeePassRPC plugin: a real WebSocket server speaking KeePassRPC's SRP pairing,
/// key re-authentication and encrypted JSON-RPC, using <see cref="KeePassRpcClient"/>'s own crypto primitives.
/// It behaves like KeePassRPC where that has caught a bug (issues #497 and #498); keep it that way.
/// </summary>
internal sealed class FakeKeePassRpcServer : IDisposable
{
    private readonly string _pairingCode;
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private bool _disposed;

    private const string RootGroupUuid = "root-group";
    private static readonly string[] s_keysDoNotMatch = ["Keys do not match"];
    private static readonly string[] s_storedKeyNotFound = ["Stored key not found"];

    public int Port { get; }

    /// <summary>Behave like a KeePassRPC whose permitted origins don't include PolyTerm's (issue #497).</summary>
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

    /// <summary>The user removes PolyTerm's stored key in KeePass, so it has to pair again.</summary>
    public void ForgetClients()
    {
        PairedClientId = null;
        PairedSharedKeyHex = null;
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

    /// <summary>KeePass quits. Safe to call twice, so a test can take it away part-way through.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch { /* best-effort */ }
        _listener.Close();
        _cts.Dispose();
    }
}
