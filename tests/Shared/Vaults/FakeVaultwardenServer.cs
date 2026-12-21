using System.Net;
using System.Security.Cryptography;
using System.Text;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.TestSupport;

/// <summary>
/// A minimal, real HTTP server standing in for a Vaultwarden/Bitwarden identity+sync API, routing by
/// path. Canned responses are configurable per test via the public properties; defaults are a
/// successful, fast (low-iteration) PBKDF2 KDF config and an empty sync. <see cref="AddAccount"/> gives it an
/// account that behaves like a real one: the password is checked, and <see cref="Deauthorise"/> ends its sessions.
/// </summary>
internal sealed class FakeVaultwardenServer : IDisposable
{
    // Deliberately tiny iteration count - correctness of PBKDF2 itself is BitwardenCryptoTests' job;
    // this just needs to be fast and match what the tests' keys are derived against.
    public static readonly BitwardenKdfConfig Kdf = new(0, 5, null, null);

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public string BaseUrl { get; }
    public int TokenStatusCode { get; set; } = 200;
    public string TokenResponseBody { get; set; } = """{"access_token":"unused","refresh_token":"unused"}""";
    public string SyncResponseBody { get; set; } = """{"profile":{"organizations":[]},"ciphers":[]}""";
    public int SyncStatusCode { get; set; } = 200;
    public int RevisionDateStatusCode { get; set; } = 200;
    public bool RequireTwoFactor { get; set; }

    /// <summary>When set, the password login is refused unless it sends this master password hash, as the server does.</summary>
    public string? MasterPasswordHash { get; set; }

    /// <summary>When set, authenticated endpoints (<c>/api/sync</c>, <c>/api/accounts/revision-date</c>) return 401 unless <c>Authorization: Bearer &lt;value&gt;</c> matches.</summary>
    public string? RequiredAccessToken { get; set; }

    /// <summary>Response for a <c>grant_type=refresh_token</c> request specifically - distinct from <see cref="TokenResponseBody"/>, which only ever handles the initial password grant.</summary>
    public int RefreshStatusCode { get; set; } = 200;
    public string RefreshResponseBody { get; set; } = """{"access_token":"refreshed-access-token","refresh_token":"refreshed-refresh-token"}""";

    /// <summary>When set, a refresh request isn't answered until this completes; other requests are still served meanwhile.</summary>
    public Task? HoldRefreshUntil { get; set; }

    /// <summary>When set, <c>/api/sync</c> isn't answered until this completes; other requests are still served meanwhile.</summary>
    public Task? HoldSyncUntil { get; set; }

    /// <summary>When set, <c>/api/accounts/revision-date</c> isn't answered until this completes; other requests are still served meanwhile.</summary>
    public Task? HoldRevisionDateUntil { get; set; }

    private int _refreshCallCount;
    private int _syncCallCount;
    private int _revisionDateCallCount;
    private int _sessions;
    private string? _userKeyEncString;

    public int RefreshCallCount => Volatile.Read(ref _refreshCallCount);
    public int SyncCallCount => Volatile.Read(ref _syncCallCount);
    public int RevisionDateCallCount => Volatile.Read(ref _revisionDateCallCount);
    public string? LastRefreshTokenReceived { get; private set; }

    private readonly TaskCompletionSource _refreshRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _syncRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes once a refresh request has arrived.</summary>
    public Task RefreshRequested => _refreshRequested.Task;

    /// <summary>Completes once a sync request has arrived.</summary>
    public Task SyncRequested => _syncRequested.Task;

    public FakeVaultwardenServer()
    {
        var port = GetFreeTcpPort();
        BaseUrl = $"http://localhost:{port}";
        _listener = new HttpListener();
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    /// <summary>
    /// Gives the server an account. Returns its user key, which its items are encrypted with (see
    /// <see cref="Encrypt(string, byte[])"/>).
    /// </summary>
    public byte[] AddAccount(string email, string password)
    {
        var masterKey = BitwardenCrypto.DeriveMasterKey(password, email, Kdf);
        var userKey = RandomNumberGenerator.GetBytes(64);
        MasterPasswordHash = BitwardenCrypto.ComputeMasterPasswordHash(masterKey, password);
        _userKeyEncString = Encrypt(userKey, BitwardenCrypto.StretchKey(masterKey));
        IssueTokens();
        return userKey;
    }

    /// <summary>
    /// "Deauthorise sessions" in the web vault, for an account added with <see cref="AddAccount"/>: the tokens
    /// already issued stop working, and logging in again issues new ones.
    /// </summary>
    public void Deauthorise()
    {
        RefreshStatusCode = (int)HttpStatusCode.BadRequest;
        RefreshResponseBody = """{"error":"invalid_grant"}""";
        IssueTokens();
    }

    private void IssueTokens()
    {
        var token = $"access-{++_sessions}";
        RequiredAccessToken = token;
        TokenResponseBody = $$"""{"access_token":"{{token}}","refresh_token":"refresh-{{_sessions}}","Key":"{{_userKeyEncString}}"}""";
    }

    /// <summary>A type 2 EncString of <paramref name="plaintext"/>, as the server stores a field.</summary>
    public static string Encrypt(string plaintext, byte[] key) => Encrypt(Encoding.UTF8.GetBytes(plaintext), key);

    public static string Encrypt(byte[] plainBytes, byte[] key)
    {
        var encKey = key[..32];
        var macKey = key[32..];

        using var aes = Aes.Create();
        aes.Key = encKey;
        aes.GenerateIV();
        using var encryptor = aes.CreateEncryptor();
        var cipherBytes = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);

        var macInput = new byte[aes.IV.Length + cipherBytes.Length];
        aes.IV.CopyTo(macInput, 0);
        cipherBytes.CopyTo(macInput, aes.IV.Length);
        var mac = HMACSHA256.HashData(macKey, macInput);

        return $"2.{Convert.ToBase64String(aes.IV)}|{Convert.ToBase64String(cipherBytes)}|{Convert.ToBase64String(mac)}";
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

            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync(_cts.Token).ConfigureAwait(false);

            var (status, response) = ctx.Request.Url!.AbsolutePath switch
            {
                "/identity/accounts/prelogin" => (200, $$"""{"kdf":{{Kdf.KdfType}},"kdfIterations":{{Kdf.Iterations}},"kdfMemory":null,"kdfParallelism":null}"""),
                "/identity/connect/token" => HandleToken(body),
                "/api/sync" => HandleSync(ctx.Request),
                "/api/accounts/revision-date" => HandleRevisionDate(ctx.Request),
                _ => (404, "not found"),
            };

            if (body.Contains("grant_type=refresh_token"))
            {
                _refreshRequested.TrySetResult();
                if (HoldRefreshUntil is { } release)
                {
                    _ = RespondAfterAsync(release, ctx, status, response);
                    continue;
                }
            }

            if (ctx.Request.Url.AbsolutePath == "/api/sync")
            {
                _syncRequested.TrySetResult();
                if (HoldSyncUntil is { } holdSync)
                {
                    _ = RespondAfterAsync(holdSync, ctx, status, response);
                    continue;
                }
            }

            if (ctx.Request.Url.AbsolutePath == "/api/accounts/revision-date" && HoldRevisionDateUntil is { } holdRevision)
            {
                _ = RespondAfterAsync(holdRevision, ctx, status, response);
                continue;
            }

            await RespondAsync(ctx, status, response).ConfigureAwait(false);
        }
    }

    private async Task RespondAfterAsync(Task release, HttpListenerContext ctx, int status, string response)
    {
        await release.WaitAsync(_cts.Token).ConfigureAwait(false);
        await RespondAsync(ctx, status, response).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the body with a Content-Length, and writes nothing for an empty one. A zero-length write makes
    /// the managed HttpListener (macOS, Linux) end a chunked response twice; the spare terminator left on
    /// the kept-alive connection is then read as the next response's status line (issue #584).
    /// </summary>
    private async Task RespondAsync(HttpListenerContext ctx, int status, string response)
    {
        ctx.Response.StatusCode = status;
        var bytes = Encoding.UTF8.GetBytes(response);
        ctx.Response.ContentLength64 = bytes.Length;
        if (bytes.Length > 0)
            await ctx.Response.OutputStream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
        ctx.Response.Close();
    }

    /// <summary>
    /// Mirrors Vaultwarden's <c>sync</c> handler (and Bitwarden's): SSH Key items (type 5) are dropped unless the
    /// client reports version 2024.12.0 or later, and a missing header counts as too old (issue #283).
    /// </summary>
    private static string FilterSshKeysForOldClients(string syncBody, string? clientVersion)
    {
        if (Version.TryParse(clientVersion, out var version) && version >= new Version(2024, 12, 0))
            return syncBody;

        var root = System.Text.Json.Nodes.JsonNode.Parse(syncBody)!.AsObject();
        if (root["ciphers"] is System.Text.Json.Nodes.JsonArray ciphers)
        {
            foreach (var cipher in ciphers.Where(c => c?["type"]?.GetValue<int>() == 5).ToList())
                ciphers.Remove(cipher);
        }
        return root.ToJsonString();
    }

    private bool IsAuthorized(HttpListenerRequest request) =>
        RequiredAccessToken is null
        || string.Equals(request.Headers["Authorization"], $"Bearer {RequiredAccessToken}", StringComparison.Ordinal);

    private (int Status, string Body) HandleSync(HttpListenerRequest request)
    {
        Interlocked.Increment(ref _syncCallCount);
        if (!IsAuthorized(request))
            return (401, "");
        if (SyncStatusCode != 200)
            return (SyncStatusCode, "");
        return (200, FilterSshKeysForOldClients(SyncResponseBody, request.Headers["Bitwarden-Client-Version"]));
    }

    private (int Status, string Body) HandleRevisionDate(HttpListenerRequest request)
    {
        Interlocked.Increment(ref _revisionDateCallCount);
        if (!IsAuthorized(request))
            return (401, "");
        return (RevisionDateStatusCode, """{"RevisionDate":1700000000000}""");
    }

    private (int Status, string Body) HandleToken(string formBody)
    {
        if (formBody.Contains("grant_type=refresh_token"))
        {
            Interlocked.Increment(ref _refreshCallCount);
            LastRefreshTokenReceived = ParseFormField(formBody, "refresh_token");
            return (RefreshStatusCode, RefreshResponseBody);
        }

        if (MasterPasswordHash is { } hash && ParseFormField(formBody, "password") != hash)
        {
            return (400, """{"message":"Username or password is incorrect. Try again","error":"","error_description":""}""");
        }

        if (RequireTwoFactor && !formBody.Contains("two_factor_token="))
        {
            return (400, """{"error":"invalid_grant","error_description":"Two factor required.","TwoFactorProviders":["0"]}""");
        }
        return (TokenStatusCode, TokenResponseBody);
    }

    private static string? ParseFormField(string formBody, string key)
    {
        foreach (var pair in formBody.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0 && string.Equals(Uri.UnescapeDataString(pair[..idx]), key, StringComparison.Ordinal))
                return Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
        }
        return null;
    }

    private static int GetFreeTcpPort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private bool _disposed;

    /// <summary>Stops the server. Safe to call twice, so a test can take the server away part-way through.</summary>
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
