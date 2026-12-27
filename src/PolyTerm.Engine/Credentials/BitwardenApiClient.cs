using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PolyTerm.Engine.Credentials;

/// <summary>Login/unlock state, tracked purely in-memory for this process's lifetime — nothing persists across restarts, matching the CLI-based version's own <c>bw serve</c>-is-memory-only behavior.</summary>
public enum BitwardenAuthStatus
{
    /// <summary>No successful login this run — need email + master password.</summary>
    Unauthenticated,
    /// <summary>Logged in successfully earlier this run, but the decrypted session key isn't currently held (e.g. after <see cref="BitwardenApiClient.LogOut"/>) — need just the master password.</summary>
    Locked,
    /// <summary>Currently holding a decrypted user key — the vault is usable right now.</summary>
    Unlocked,
}

/// <summary>What <see cref="BitwardenApiClient.TryAutoUnlockAsync"/> did (issue #488: each outcome but two gets a status-bar notice).</summary>
public enum BitwardenAutoUnlockResult
{
    /// <summary>No remembered device to restore, or no OS keychain to read it from. Nothing was tried.</summary>
    NothingToTry,
    /// <summary>The remembered session was restored: the vault is unlocked.</summary>
    Unlocked,
    /// <summary>The vault was unlocked another way while this ran; that session was kept.</summary>
    AlreadyUnlocked,
    /// <summary>The vault server couldn't be reached, or had an error (5xx), when refreshing the remembered login. Trying later may work.</summary>
    ServerUnavailable,
    /// <summary>The server refused the remembered login (expired or revoked), or answered with something unreadable. Logging in again is needed.</summary>
    Refused,
    /// <summary>The remembered entry in the OS keychain is corrupt.</summary>
    Unreadable,
}

/// <summary>Outcome of a login or unlock attempt.</summary>
public sealed record BitwardenAuthResult(bool Success, string? ErrorMessage, bool TwoFactorRequired = false);

/// <summary>Outcome of verifying an unlocked Bitwarden session against the server (issue #500).</summary>
/// <param name="Status">The client's auth state after the check (becomes <see cref="BitwardenAuthStatus.Locked"/> if the session expired and could not be refreshed).</param>
/// <param name="Error">Non-null only when the server could not be reached to verify the session; the vault is left in its previous state.</param>
public sealed record BitwardenSessionCheck(BitwardenAuthStatus Status, string? Error = null);

/// <summary>One organization the logged-in user belongs to, with its (still RSA-wrapped) symmetric key and its name (sent unencrypted).</summary>
internal sealed record BitwardenSyncOrganization(string Id, string WrappedKey, string? Name = null);

/// <summary>A personal folder from <c>/api/sync</c>. <see cref="Name"/> is an EncString encrypted with the user key (issue #285).</summary>
internal sealed record BitwardenSyncFolder(string Id, string? Name);

/// <summary>An organization collection from <c>/api/sync</c>. <see cref="Name"/> is an EncString encrypted with that organization's key (issue #285).</summary>
internal sealed record BitwardenSyncCollection(string Id, string OrganizationId, string? Name);

/// <summary>
/// A single vault entry from <c>/api/sync</c>, fields still as raw EncStrings (undecrypted).
/// <see cref="Key"/> is the item's own symmetric key ("cipher key"), encrypted with the user key or,
/// for an organization item, that organization's key. Current Bitwarden clients add one whenever they
/// save an item, and then encrypt the item's fields with it rather than with the user/org key
/// directly. It's null for items no recent client has re-saved (issue #200).
/// <see cref="FolderId"/> and <see cref="CollectionIds"/> say where the item lives (issue #285); null/empty when it's in none.
/// <see cref="SshKey"/> is set only for an SSH Key item (type 5) whose <c>sshKey</c> object is present (issue #283).
/// <see cref="InTrash"/> is true when the item has a <c>deletedDate</c>: <c>/api/sync</c> returns trashed items too, so
/// clients can show the Trash view (issue #485).
/// </summary>
internal sealed record BitwardenSyncCipher(
    string Id, int Type, string? OrganizationId, string? Name, string? Username, string? Password, string? Key = null,
    string? FolderId = null, IReadOnlyList<string>? CollectionIds = null, BitwardenSyncSshKey? SshKey = null,
    bool InTrash = false);

/// <summary>An SSH Key item's <c>sshKey</c> object, fields still as raw EncStrings. Bitwarden stores the private key in OpenSSH format, without a passphrase (issue #283).</summary>
internal sealed record BitwardenSyncSshKey(string? PrivateKey, string? PublicKey, string? KeyFingerprint);

internal sealed record BitwardenSyncData(
    IReadOnlyList<BitwardenSyncOrganization> Organizations,
    IReadOnlyList<BitwardenSyncCipher> Ciphers,
    IReadOnlyList<BitwardenSyncFolder>? Folders = null,
    IReadOnlyList<BitwardenSyncCollection>? Collections = null);

/// <summary>
/// Everything needed to silently restore a session without the master password (issue: Bitwarden login
/// persistence) — persisted as one JSON blob in the OS keychain, opt-in via "Remember this device".
/// <see cref="UserKeyBase64"/> alone can't refresh a stale access token, and <see cref="RefreshToken"/>
/// alone can't decrypt the vault - both are needed together.
/// </summary>
internal sealed record RememberedBitwardenDevice(string UserKeyBase64, string RefreshToken);

/// <summary>
/// Talks directly to a Bitwarden/Vaultwarden server's identity + vault API and performs all
/// client-side decryption itself (see <see cref="BitwardenCrypto"/>) — issue #78's CLI-dependency
/// removal. Replaces both what <c>BitwardenCliController</c> (login/unlock via <c>bw</c>) and the
/// old <c>bw serve</c>-backed <see cref="BitwardenProvider"/> used to depend on the CLI for. Wire
/// protocol and crypto scheme verified against Vaultwarden's server source, Bitwarden's security
/// whitepaper, and the <c>bitwarden/clients</c> SDK — see the plan this was built from.
/// </summary>
public sealed class BitwardenApiClient : IDisposable
{
    // Bitwarden's own DeviceType enum (bitwarden/clients libs/common/src/enums/device-type.enum.ts) —
    // 21 = SDK, the honest category for a third-party API integration (not literally the official CLI/desktop app).
    private const string DeviceTypeSdk = "21";

    /// <summary>
    /// The Bitwarden client version PolyTerm reports in <c>Bitwarden-Client-Version</c>. Servers use it to decide
    /// which items a client can handle: both Bitwarden and Vaultwarden leave SSH Key items (type 5) out of
    /// <c>/api/sync</c> unless the client reports 2024.12.0 or later, and treat a missing header as too old
    /// (issue #283). Raise it only when PolyTerm handles whatever the newer version would unlock.
    /// </summary>
    internal const string ReportedClientVersion = "2024.12.0";

    private const string SessionExpiredMessage = "Bitwarden session has expired — unlock the vault to continue.";
    private const string VerifyUnavailableMessage = "Could not reach the Bitwarden server to verify the session.";

    /// <summary>
    /// Time limit for <see cref="VerifySessionAsync"/>'s lightweight <c>/api/accounts/revision-date</c> check so a
    /// server that accepts connections without answering fails promptly (issue #653).
    /// </summary>
    internal TimeSpan VerifyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly BitwardenProviderOptions _options;
    private readonly OsKeychainProvider _keychain;
    private readonly ILogger<BitwardenApiClient> _logger;
    private readonly HttpClient _http;

    // In-memory session state, valid only while this process is running - except _refreshToken and
    // _userKey, which are also (opt-in) persisted to the OS keychain via RememberThisDeviceAsync so
    // TryAutoUnlockAsync can restore a session on a future run without the master password.
    private string? _accessToken;
    private string? _refreshToken;
    private string? _loggedInEmail;
    private byte[]? _userKey; // 64 bytes: 32 AES key + 32 MAC key
    private RSA? _rsaPrivateKey;
    private readonly Dictionary<string, byte[]> _orgKeyCache = new();
    private int? _pendingTwoFactorProvider;
    private bool _isDeviceRemembered;
    private string? _serverError;
    private long _requestSequence;
    private long _lastSuccessSequence;

    // Held while a password login, auto-unlock, lock, reachability change or token refresh updates the in-memory session.
    private readonly Lock _sessionLock = new();

    // Serialises mid-session refresh grants (issue #500) so concurrent 401s share one refresh instead of
    // racing on a single-use rotated refresh token.
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    public BitwardenApiClient(BitwardenProviderOptions options, OsKeychainProvider keychain, ILogger<BitwardenApiClient> logger)
    {
        _options = options;
        _keychain = keychain;
        _logger = logger;
        _http = new HttpClient { BaseAddress = new Uri(options.BaseUrl.TrimEnd('/') + "/") };
        _http.DefaultRequestHeaders.Add("Bitwarden-Client-Version", ReportedClientVersion);
    }

    /// <summary>Current auth state, purely from in-memory session data — no network call.</summary>
    public BitwardenAuthStatus CheckStatus()
    {
        lock (_sessionLock) return CheckStatusLocked();
    }

    private BitwardenAuthStatus CheckStatusLocked() =>
        _userKey is not null ? BitwardenAuthStatus.Unlocked
        : _loggedInEmail is not null ? BitwardenAuthStatus.Locked
        : BitwardenAuthStatus.Unauthenticated;

    public Task<BitwardenAuthStatus> CheckStatusAsync(CancellationToken ct = default) => Task.FromResult(CheckStatus());

    /// <summary>
    /// Raised when <see cref="CheckStatus"/> or <see cref="ServerError"/> starts returning something else: after a
    /// login, an unlock, an auto-unlock, <see cref="Lock"/>, <see cref="LogOut"/>, or a vault request finding the
    /// server unreachable or answering again (issues #487, #653). Raised on the thread that made the change, which
    /// can be a pool thread.
    /// </summary>
    public event EventHandler? StatusChanged;

    /// <summary>The account logged in this run, whether or not the vault is locked now; null when logged out.</summary>
    public string? AccountEmail => _loggedInEmail;

    /// <summary>The vault server this client talks to.</summary>
    public string BaseUrl => _options.BaseUrl;

    /// <summary>
    /// Non-null while unlocked and the last vault request couldn't reach the server or got a server error; cleared as
    /// soon as a request succeeds or the session locks/logs out (issue #653).
    /// </summary>
    public string? ServerError
    {
        get { lock (_sessionLock) return _serverError; }
    }

    private BitwardenAuthStatus _reportedStatus = BitwardenAuthStatus.Unauthenticated;
    private string? _reportedServerError;

    /// <summary>Raises <see cref="StatusChanged"/> if the auth status or server reachability differs from what was last reported.</summary>
    private void ReportStatus()
    {
        bool changed;
        lock (_sessionLock)
        {
            var status = CheckStatusLocked();
            changed = status != _reportedStatus || !string.Equals(_serverError, _reportedServerError, StringComparison.Ordinal);
            _reportedStatus = status;
            _reportedServerError = _serverError;
        }
        if (changed) StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Starts a vault request and returns its monotonic sequence number for reachability ordering (issue #653).</summary>
    private long BeginRequest()
    {
        lock (_sessionLock) return ++_requestSequence;
    }

    /// <summary>Records that a request started at <paramref name="requestSequence"/> reached the server, clearing any server error.</summary>
    private void RecordServerSuccess(long requestSequence)
    {
        lock (_sessionLock)
        {
            if (requestSequence > _lastSuccessSequence)
                _lastSuccessSequence = requestSequence;
            _serverError = null;
        }
        ReportStatus();
    }

    /// <summary>
    /// Records that a request started at <paramref name="requestSequence"/> failed to reach the server, unless a newer
    /// request has already succeeded or the vault is no longer unlocked (issue #653).
    /// </summary>
    private void RecordServerError(string error, long requestSequence)
    {
        lock (_sessionLock)
        {
            if (_userKey is null || requestSequence < _lastSuccessSequence)
                return;
            _serverError = error;
        }
        ReportStatus();
    }

    /// <summary>Logs in with an account email + master password, optionally with a 2FA code if the account requires one (see <see cref="BitwardenAuthResult.TwoFactorRequired"/>).</summary>
    public Task<BitwardenAuthResult> LoginAsync(string email, string masterPassword, string? twoFactorCode, CancellationToken ct = default) =>
        LoginCoreAsync(email, masterPassword, twoFactorCode, ct);

    /// <summary>Re-authenticates using the email from an earlier successful login this run (the "Locked" state), optionally with a 2FA code if the server asks for one again.</summary>
    public async Task<BitwardenAuthResult> UnlockAsync(string masterPassword, string? twoFactorCode, CancellationToken ct = default)
    {
        if (_loggedInEmail is null)
            return new BitwardenAuthResult(false, "No cached email from an earlier login this session — please provide your email again.");
        return await LoginCoreAsync(_loggedInEmail, masterPassword, twoFactorCode, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Clears all in-memory session state (both keys and the cached email), returning to
    /// <see cref="BitwardenAuthStatus.Unauthenticated"/>. Deliberately does NOT touch anything persisted
    /// by <see cref="RememberThisDeviceAsync"/> - locking/logging out mid-session must not silently opt
    /// the machine out of "remember me" behind the user's back. Use <see cref="ForgetDeviceAsync"/> to
    /// actually remove the persisted entry.
    /// </summary>
    public void LogOut()
    {
        lock (_sessionLock)
        {
            _loggedInEmail = null;
            ClearKeys();
        }
        ReportStatus();
    }

    /// <summary>
    /// Locks the vault for the rest of this run (issue #487): clears the keys and tokens but keeps the account,
    /// so the status becomes <see cref="BitwardenAuthStatus.Locked"/> and <see cref="UnlockAsync"/> needs only the
    /// master password. Like <see cref="LogOut"/>, it leaves a remembered device alone, so the next start-up can
    /// still unlock automatically.
    /// </summary>
    public void Lock()
    {
        lock (_sessionLock) ClearKeys();
        ReportStatus();
    }

    /// <summary>Clears everything that lets the vault be read. Call while holding <see cref="_sessionLock"/>.</summary>
    private void ClearKeys()
    {
        _accessToken = null;
        _refreshToken = null;
        _userKey = null;
        _isDeviceRemembered = false;
        _serverError = null;
        _lastSuccessSequence = ++_requestSequence;
        _rsaPrivateKey?.Dispose();
        _rsaPrivateKey = null;
        _orgKeyCache.Clear();
    }

    /// <summary>Locks the vault only if it still holds <paramref name="expectedUserKey"/>, so a stale failure can't clobber a newer login.</summary>
    private void LockIfSameSession(byte[] expectedUserKey)
    {
        lock (_sessionLock)
        {
            if (!ReferenceEquals(_userKey, expectedUserKey)) return;
            ClearKeys();
        }
        ReportStatus();
    }

    /// <summary>
    /// Attempts to silently restore a session from an OS-keychain-persisted "Remember this device" entry
    /// (issue: Bitwarden login persistence) - no master password, no prompt. Safe to call unconditionally
    /// at startup: never throws, and says what happened (issue #488). <see cref="BitwardenAutoUnlockResult.NothingToTry"/>
    /// when no entry was ever written or the keychain can't be used (including Linux without <c>secret-tool</c>
    /// installed); a failure kind for a corrupt entry, a revoked/expired refresh token or no network. Changes
    /// nothing and returns <see cref="BitwardenAutoUnlockResult.AlreadyUnlocked"/> if the vault is already
    /// unlocked: reading the keychain can wait on an access prompt (macOS) and the token refresh on the network,
    /// and a password login finished meanwhile must not be replaced.
    /// </summary>
    public async Task<BitwardenAutoUnlockResult> TryAutoUnlockAsync(string email, CancellationToken ct = default)
    {
        CredentialMaterial material;
        try
        {
            material = await _keychain.ResolveAsync(RememberedDeviceReference(email), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "No remembered Bitwarden device to restore.");
            return BitwardenAutoUnlockResult.NothingToTry;
        }

        RememberedBitwardenDevice? remembered;
        byte[] userKey;
        try
        {
            using (material)
            {
                if (material.Secret is null) return BitwardenAutoUnlockResult.NothingToTry;
                remembered = JsonSerializer.Deserialize<RememberedBitwardenDevice>(material.Secret);
            }
            if (remembered is null) throw new JsonException("The entry is empty.");
            userKey = Convert.FromBase64String(remembered.UserKeyBase64);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentNullException)
        {
            _logger.LogWarning(ex, "The remembered Bitwarden device entry is corrupt; ignoring it.");
            return BitwardenAutoUnlockResult.Unreadable;
        }
        if (_userKey is not null)
        {
            _logger.LogDebug("The vault was unlocked while auto-unlock read the keychain; keeping that session.");
            return BitwardenAutoUnlockResult.AlreadyUnlocked; // before the refresh, so the remembered token isn't used for nothing
        }

        var (refreshed, failure, _) = await RefreshAccessTokenAsync(remembered.RefreshToken, ct).ConfigureAwait(false);
        if (refreshed is null) return failure;

        lock (_sessionLock)
        {
            if (_userKey is not null)
            {
                _logger.LogDebug("The vault was unlocked while auto-unlock refreshed its token; keeping that session.");
                return BitwardenAutoUnlockResult.AlreadyUnlocked;
            }

            _accessToken = refreshed.AccessToken;
            _refreshToken = refreshed.RefreshToken ?? remembered.RefreshToken;
            _userKey = userKey;
            _loggedInEmail = email;
            _isDeviceRemembered = true;
            _serverError = null;
            _lastSuccessSequence = ++_requestSequence;
            // The next sync restores the RSA private key (see RestorePrivateKey).
            _rsaPrivateKey?.Dispose();
            _rsaPrivateKey = null;
            _orgKeyCache.Clear();
        }
        ReportStatus();

        // Re-persist if the server rotated the refresh token, so the next restart uses the live one.
        if (refreshed.RefreshToken is not null && refreshed.RefreshToken != remembered.RefreshToken)
            await RememberThisDeviceAsync(ct).ConfigureAwait(false);

        return BitwardenAutoUnlockResult.Unlocked;
    }

    /// <summary>
    /// Persists enough of the current session to the OS keychain (Credential Manager on Windows, the login
    /// keychain on macOS, Secret Service on Linux) that <see cref="TryAutoUnlockAsync"/> can silently restore it on a future run
    /// with no master password - "Remember this device". Best-effort: returns false (logged, never
    /// thrown) rather than surfacing a blocking error to the caller, since failing to remember shouldn't
    /// fail the login itself.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not currently <see cref="BitwardenAuthStatus.Unlocked"/>.</exception>
    public async Task<bool> RememberThisDeviceAsync(CancellationToken ct = default)
    {
        byte[]? userKey;
        string? loggedInEmail;
        string? refreshToken;
        lock (_sessionLock)
        {
            userKey = _userKey;
            loggedInEmail = _loggedInEmail;
            refreshToken = _refreshToken;
        }

        if (userKey is null || loggedInEmail is null)
            throw new InvalidOperationException("Cannot remember this device before a successful login/unlock this run.");
        if (refreshToken is null)
        {
            _logger.LogWarning("No refresh token from this login - cannot remember this device.");
            return false;
        }

        var blob = new RememberedBitwardenDevice(Convert.ToBase64String(userKey), refreshToken);
        var json = JsonSerializer.Serialize(blob);

        try
        {
            await _keychain.WriteAsync(BuildKeychainTarget(loggedInEmail), loggedInEmail, json, ct).ConfigureAwait(false);
            lock (_sessionLock)
            {
                if (ReferenceEquals(_userKey, userKey))
                    _isDeviceRemembered = true;
            }
            return true;
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "Could not remember this device in the OS keychain.");
            return false;
        }
    }

    /// <summary>Removes a device remembered via <see cref="RememberThisDeviceAsync"/>. An unsupported platform or a nonexistent entry counts as already forgotten; any other failure is thrown, since the entry may still be there.</summary>
    /// <exception cref="InvalidOperationException">The Linux or macOS keychain couldn't be used.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">Windows Credential Manager couldn't delete the entry.</exception>
    public async Task ForgetDeviceAsync(string email, CancellationToken ct = default)
    {
        try
        {
            await OsKeychainProvider.DeleteAsync(BuildKeychainTarget(email), ct).ConfigureAwait(false);
            lock (_sessionLock)
            {
                if (string.Equals(_loggedInEmail, email, StringComparison.OrdinalIgnoreCase))
                    _isDeviceRemembered = false;
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException)
        {
            _logger.LogDebug(ex, "No remembered Bitwarden device to forget on this platform.");
        }
    }

    /// <summary>
    /// <see cref="ForgetDeviceAsync"/> for use after a login, which mustn't fail because of it (issue #553): a keychain
    /// that can't delete the entry is logged, and false returned.
    /// </summary>
    public async Task<bool> TryForgetDeviceAsync(string email, CancellationToken ct = default)
    {
        try
        {
            await ForgetDeviceAsync(email, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogWarning(ex, "Could not forget the remembered Bitwarden device in the OS keychain.");
            return false;
        }
    }

    /// <summary>
    /// Whether <paramref name="email"/> has a device remembered by <see cref="RememberThisDeviceAsync"/> (issue #553), so
    /// the login dialog can start with "Remember this device" ticked. Says nothing about whether the server still
    /// accepts it. Never throws: a keychain that can't be read counts as nothing remembered. It reads the entry, so on
    /// macOS it can wait on the same access prompt as <see cref="TryAutoUnlockAsync"/>.
    /// </summary>
    public async Task<bool> IsDeviceRememberedAsync(string email, CancellationToken ct = default)
    {
        try
        {
            using var material = await _keychain.ResolveAsync(RememberedDeviceReference(email), ct).ConfigureAwait(false);
            return material.Secret is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Couldn't check for a remembered Bitwarden device.");
            return false;
        }
    }

    private CredentialReference RememberedDeviceReference(string email) =>
        new(OsKeychainProvider.Id, $"{BuildKeychainTarget(email)}|{email}");

    /// <summary>
    /// Exchanges a refresh token for a fresh access token via the OAuth refresh grant - the only way to
    /// get a live access token without re-deriving the master key, used by <see cref="TryAutoUnlockAsync"/>.
    /// Never throws: on failure, returns no tokens and why (issue #488): <see cref="BitwardenAutoUnlockResult.ServerUnavailable"/>
    /// for a network failure or a server error, <see cref="BitwardenAutoUnlockResult.Refused"/> for any other
    /// non-2xx response (a revoked/expired refresh token) or an unparseable body.
    /// </summary>
    private async Task<(RefreshedTokens? Tokens, BitwardenAutoUnlockResult Failure, string? ErrorDetail)> RefreshAccessTokenAsync(string refreshToken, CancellationToken ct)
    {
        const BitwardenAutoUnlockResult refused = BitwardenAutoUnlockResult.Refused;
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "cli",
            ["refresh_token"] = refreshToken,
            ["device_identifier"] = _options.DeviceIdentifier,
            ["device_name"] = "PolyTerm",
            ["device_type"] = DeviceTypeSdk,
        };

        HttpResponseMessage resp;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            resp = await _http.PostAsync("identity/connect/token", content, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _logger.LogDebug(ex, "Could not reach the vault server to refresh the access token.");
            return (null, BitwardenAutoUnlockResult.ServerUnavailable, ex.Message);
        }
        catch (TaskCanceledException ex)
        {
            _logger.LogDebug(ex, "Timed out reaching the vault server to refresh the access token.");
            return (null, BitwardenAutoUnlockResult.ServerUnavailable, "the request timed out.");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogDebug("Refresh token grant failed with {StatusCode}.", resp.StatusCode);
                return (int)resp.StatusCode >= 500
                    ? (null, BitwardenAutoUnlockResult.ServerUnavailable, $"HTTP {(int)resp.StatusCode}.")
                    : (null, refused, null);
            }

            try
            {
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (!root.TryGetProperty("access_token", out var tokenProp) || tokenProp.GetString() is not { } accessToken)
                    return (null, refused, null);
                var newRefreshToken = root.TryGetProperty("refresh_token", out var r) ? r.GetString() : null;
                return (new RefreshedTokens(accessToken, newRefreshToken), refused, null);
            }
            catch (JsonException ex)
            {
                _logger.LogDebug(ex, "Refresh token grant returned an unparseable response.");
                return (null, refused, null);
            }
        }
    }

    /// <summary>What a successful refresh grant returns; <see cref="RefreshToken"/> is null unless the server rotated it.</summary>
    private sealed record RefreshedTokens(string AccessToken, string? RefreshToken);

    /// <summary>Stable, per-account-and-server OS keychain target - scoping by both means switching either just orphans the old entry rather than colliding with or overwriting it.</summary>
    internal string BuildKeychainTarget(string email) =>
        $"PolyTerm/Bitwarden/{_options.BaseUrl.TrimEnd('/')}/{email.Trim().ToLowerInvariant()}";

    private async Task<BitwardenAuthResult> LoginCoreAsync(string email, string masterPassword, string? twoFactorCode, CancellationToken ct)
    {
        BitwardenKdfConfig kdf;
        try
        {
            kdf = await PreloginAsync(email, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return new BitwardenAuthResult(false, $"Could not reach the vault server for prelogin: {ex.Message}");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // JSON, but without the settings, or with something else in their place.
            _logger.LogDebug(ex, "Bitwarden prelogin returned an answer without usable key derivation settings.");
            return new BitwardenAuthResult(false, "The vault server's answer had no usable key derivation settings.");
        }

        // Before the master password is used for anything: the server chooses these.
        if (kdf.WhyRefused() is { } reason)
            return new BitwardenAuthResult(false, $"The vault server's key derivation settings aren't safe to use: {reason}. Your password was not sent.");

        byte[] masterKey;
        try
        {
            masterKey = BitwardenCrypto.DeriveMasterKey(masterPassword, email, kdf);
        }
        catch (Exception ex)
        {
            return new BitwardenAuthResult(false, $"Key derivation failed: {ex.Message}");
        }

        var masterPasswordHash = BitwardenCrypto.ComputeMasterPasswordHash(masterKey, masterPassword);

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "cli",
            ["username"] = email,
            ["password"] = masterPasswordHash,
            ["scope"] = "api offline_access",
            ["device_identifier"] = _options.DeviceIdentifier,
            ["device_name"] = "PolyTerm",
            ["device_type"] = DeviceTypeSdk,
        };
        if (!string.IsNullOrEmpty(twoFactorCode))
        {
            form["two_factor_token"] = twoFactorCode;
            form["two_factor_provider"] = (_pendingTwoFactorProvider ?? 0).ToString(CultureInfo.InvariantCulture);
        }

        HttpResponseMessage resp;
        try
        {
            using var content = new FormUrlEncodedContent(form);
            resp = await _http.PostAsync("identity/connect/token", content, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new BitwardenAuthResult(false, $"Could not reach the vault server: {ex.Message}");
        }

        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            var failure = ParseLoginError(body);
            _logger.LogDebug("Bitwarden login failed: HTTP {StatusCode}: {Reason}", (int)resp.StatusCode, failure.ErrorMessage);
            return failure;
        }

        return ParseLoginSuccess(email, masterKey, body);
    }

    /// <summary>
    /// Reads a failed token response. The readable reason is in a different field per server (issue #509):
    /// Vaultwarden sends <c>"error"</c> and <c>"error_description"</c> as empty strings, with the text in
    /// <c>message</c> and <c>errorModel.message</c>; Bitwarden's own server puts a code such as
    /// <c>invalid_username_or_password</c> in <c>error_description</c> and the text in <c>ErrorModel.Message</c>.
    /// So the message fields come first, then <c>error_description</c>, and an empty field never wins.
    /// </summary>
    private BitwardenAuthResult ParseLoginError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new BitwardenAuthResult(false, "Login failed with an unrecognized error response.");

            var error = TextProperty(root, "error");
            var description = TextProperty(root, "error_description");
            var twoFactorRequired = error == "invalid_grant" && description?.Contains("Two factor", StringComparison.OrdinalIgnoreCase) == true;

            if (twoFactorRequired && root.TryGetProperty("TwoFactorProviders", out var providers) && providers.GetArrayLength() > 0)
                _pendingTwoFactorProvider = int.Parse(providers[0].GetString() ?? "0", CultureInfo.InvariantCulture);

            if (twoFactorRequired)
                return new BitwardenAuthResult(false, "Two-factor authentication code required.", true);

            var reason = (FindProperty(root, "errorModel") is { } model ? TextProperty(model, "message") : null)
                ?? TextProperty(root, "message")
                ?? description
                ?? "Login failed.";
            return new BitwardenAuthResult(false, reason);
        }
        catch (JsonException)
        {
            return new BitwardenAuthResult(false, "Login failed with an unrecognized error response.");
        }
    }

    /// <summary>A property of an object, matched without regard to case (servers differ: <c>message</c>, <c>Message</c>).</summary>
    private static JsonElement? FindProperty(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }
        return null;
    }

    /// <summary>A string property's text, or null when it's missing, not a string, or blank.</summary>
    private static string? TextProperty(JsonElement obj, string name) =>
        FindProperty(obj, name) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : null;

    private BitwardenAuthResult ParseLoginSuccess(string email, byte[] masterKey, string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (!root.TryGetProperty("access_token", out var tokenProp) || !root.TryGetProperty("Key", out var keyProp))
            return new BitwardenAuthResult(false, "Unexpected login response: missing access_token or Key.");

        byte[] userKey;
        try
        {
            var stretchedKey = BitwardenCrypto.StretchKey(masterKey);
            var keyEnc = BitwardenEncString.Parse(keyProp.GetString()!);
            userKey = BitwardenCrypto.DecryptSymmetric(keyEnc, stretchedKey);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return new BitwardenAuthResult(false, $"Could not decrypt the vault key: {ex.Message}");
        }

        var rsaPrivateKey = GetOptionalString(root, "PrivateKey") is { Length: > 0 } privateKey
            ? TryDecryptPrivateKey(privateKey, userKey)
            : null;

        var accessToken = tokenProp.GetString();
        // "offline_access" is already requested in the login form's scope specifically so the server
        // includes this - previously parsed by nothing and silently discarded.
        var refreshToken = root.TryGetProperty("refresh_token", out var refreshProp) ? refreshProp.GetString() : null;

        lock (_sessionLock)
        {
            _accessToken = accessToken;
            _refreshToken = refreshToken;
            _loggedInEmail = email;
            _userKey = userKey;
            _isDeviceRemembered = false;
            _serverError = null;
            _lastSuccessSequence = ++_requestSequence;
            _rsaPrivateKey?.Dispose();
            _rsaPrivateKey = rsaPrivateKey;
            _orgKeyCache.Clear();
            _pendingTwoFactorProvider = null;
        }
        ReportStatus();

        return new BitwardenAuthResult(true, null);
    }

    /// <summary>
    /// Decrypts and imports the account's RSA private key, which unwraps organization keys. Returns null (logged)
    /// if it can't be: organization items are then unavailable, but personal items still work.
    /// </summary>
    private RSA? TryDecryptPrivateKey(string encryptedPrivateKey, byte[] userKey)
    {
        var rsa = RSA.Create();
        try
        {
            var privateKey = BitwardenCrypto.DecryptSymmetric(BitwardenEncString.Parse(encryptedPrivateKey), userKey);
            try
            {
                rsa.ImportPkcs8PrivateKey(privateKey, out _);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(privateKey);
            }
            return rsa;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or NotSupportedException)
        {
            rsa.Dispose();
            _logger.LogWarning(ex, "Could not decrypt the account's RSA private key — organization-shared items won't be available.");
            return null;
        }
    }

    /// <summary>
    /// Auto-unlock restores the user key but not the RSA private key, which a password login reads from the
    /// token response. <c>/api/sync</c> returns it too, encrypted with the user key, so it's read from there
    /// rather than saved in the keychain (issue #384). Does nothing if the session already has it.
    /// </summary>
    private void RestorePrivateKey(JsonElement profile, byte[] userKey)
    {
        if (_rsaPrivateKey is not null) return;
        if (GetEncryptedPrivateKey(profile) is not { } encryptedPrivateKey) return;
        if (TryDecryptPrivateKey(encryptedPrivateKey, userKey) is not { } rsa) return;

        lock (_sessionLock)
        {
            // Not if the session changed while the sync was in flight, or another sync got here first.
            if (_rsaPrivateKey is null && ReferenceEquals(_userKey, userKey))
                _rsaPrivateKey = rsa;
            else
                rsa.Dispose();
        }
    }

    /// <summary>
    /// <c>profile.privateKey</c>, or its replacement <c>profile.accountKeys.publicKeyEncryptionKeyPair.wrappedPrivateKey</c>:
    /// Bitwarden's server marks the former obsolete. Vaultwarden currently sends both.
    /// </summary>
    private static string? GetEncryptedPrivateKey(JsonElement profile)
    {
        if (GetOptionalString(profile, "privateKey") is { Length: > 0 } privateKey) return privateKey;

        return profile.TryGetProperty("accountKeys", out var accountKeys) && accountKeys.ValueKind == JsonValueKind.Object &&
               accountKeys.TryGetProperty("publicKeyEncryptionKeyPair", out var keyPair) && keyPair.ValueKind == JsonValueKind.Object &&
               GetOptionalString(keyPair, "wrappedPrivateKey") is { Length: > 0 } wrapped
            ? wrapped
            : null;
    }

    private async Task<BitwardenKdfConfig> PreloginAsync(string email, CancellationToken ct)
    {
        var resp = await _http.PostAsJsonAsync("identity/accounts/prelogin", new { email }, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement;
        return new BitwardenKdfConfig(
            root.GetProperty("kdf").GetInt32(),
            root.GetProperty("kdfIterations").GetInt32(),
            root.TryGetProperty("kdfMemory", out var mem) && mem.ValueKind == JsonValueKind.Number ? mem.GetInt32() : null,
            root.TryGetProperty("kdfParallelism", out var par) && par.ValueKind == JsonValueKind.Number ? par.GetInt32() : null);
    }

    /// <summary>
    /// Verifies that an unlocked session is still accepted by the server (issue #500), using the lightweight
    /// <c>/api/accounts/revision-date</c> endpoint. Refreshes an expired access token silently if possible;
    /// locks the vault (and raises <see cref="StatusChanged"/>) if the server refuses the session. Makes no
    /// network call when the vault is already locked or logged out, and never throws on server errors.
    /// </summary>
    public async Task<BitwardenSessionCheck> VerifySessionAsync(CancellationToken ct = default)
    {
        var current = CheckStatus();
        if (current != BitwardenAuthStatus.Unlocked)
            return new BitwardenSessionCheck(current);

        var startedAt = BeginRequest();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(VerifyTimeout);

        try
        {
            var (resp, _) = await SendAuthenticatedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, "api/accounts/revision-date"), startedAt, timeoutCts.Token).ConfigureAwait(false);
            using (resp)
            {
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Bitwarden session check returned HTTP {StatusCode}.", (int)resp.StatusCode);
                    var error = $"Could not reach the Bitwarden server to verify the session: HTTP {(int)resp.StatusCode}.";
                    RecordServerError(error, startedAt);
                    return new BitwardenSessionCheck(CheckStatus(), error);
                }
            }
            RecordServerSuccess(startedAt);
            return new BitwardenSessionCheck(CheckStatus());
        }
        catch (VaultUnavailableException ex) when (ex.Problem == VaultProblem.NotRunning)
        {
            _logger.LogDebug(ex, "Could not reach the Bitwarden server to verify the session.");
            RecordServerError(ex.Message, startedAt);
            return new BitwardenSessionCheck(CheckStatus(), ex.Message);
        }
        catch (VaultUnavailableException)
        {
            return new BitwardenSessionCheck(CheckStatus());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogDebug(ex, "Timed out reaching the Bitwarden server to verify the session.");
            var error = $"{VerifyUnavailableMessage} The request timed out.";
            RecordServerError(error, startedAt);
            return new BitwardenSessionCheck(CheckStatus(), error);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Could not reach the Bitwarden server to verify the session.");
            var error = $"Could not reach the Bitwarden server to verify the session: {ex.Message}";
            RecordServerError(error, startedAt);
            return new BitwardenSessionCheck(CheckStatus(), error);
        }
    }

    /// <summary>
    /// Fetches and lightly parses <c>/api/sync</c> — ciphers and org memberships stay as raw EncStrings; decryption is
    /// the caller's job (<see cref="BitwardenProvider"/>), via <see cref="DecryptWithUserKey"/>/<see cref="TryGetOrganizationKey"/>.
    /// Reports an unreachable or failing server as a <see cref="VaultUnavailableException"/> with
    /// <see cref="VaultProblem.NotRunning"/>, leaving the session unlocked and updating <see cref="ServerError"/>
    /// (issue #653).
    /// </summary>
    internal async Task<BitwardenSyncData> SyncAsync(CancellationToken ct = default)
    {
        var startedAt = BeginRequest();
        HttpResponseMessage resp;
        byte[] userKey;
        try
        {
            (resp, userKey) = await SendAuthenticatedAsync(
                () => new HttpRequestMessage(HttpMethod.Get, "api/sync?excludeDomains=true"), startedAt, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            var message = $"Could not reach the Bitwarden server at {_options.BaseUrl}: {ex.Message}";
            RecordServerError(message, startedAt);
            throw ServerUnavailableException(message, ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            var message = $"Could not reach the Bitwarden server at {_options.BaseUrl}: the request timed out.";
            RecordServerError(message, startedAt);
            throw ServerUnavailableException(message, ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                var message = $"The Bitwarden server at {_options.BaseUrl} returned HTTP {(int)resp.StatusCode}.";
                RecordServerError(message, startedAt);
                throw ServerUnavailableException(message);
            }

            RecordServerSuccess(startedAt);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false));
            var root = doc.RootElement;

            var organizations = new List<BitwardenSyncOrganization>();
            var hasProfile = root.TryGetProperty("profile", out var profile);
            if (hasProfile) RestorePrivateKey(profile, userKey);
            if (hasProfile && profile.TryGetProperty("organizations", out var orgs))
            {
                foreach (var org in orgs.EnumerateArray())
                {
                    if (org.TryGetProperty("id", out var idProp) && org.TryGetProperty("key", out var keyProp) && keyProp.GetString() is { Length: > 0 } key)
                        organizations.Add(new BitwardenSyncOrganization(idProp.GetString()!, key, GetOptionalString(org, "name")));
                }
            }

            var ciphers = new List<BitwardenSyncCipher>();
            if (root.TryGetProperty("ciphers", out var cipherArray))
            {
                foreach (var cipher in cipherArray.EnumerateArray())
                {
                    var id = cipher.GetProperty("id").GetString()!;
                    var type = cipher.GetProperty("type").GetInt32();
                    var orgId = cipher.TryGetProperty("organizationId", out var o) ? o.GetString() : null;
                    var name = cipher.TryGetProperty("name", out var n) ? n.GetString() : null;
                    // Explicit JSON null for items without their own key; GetString() returns null for that.
                    var itemKey = cipher.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                    string? username = null, password = null;
                    // Bitwarden's real /api/sync response includes a "login" key set to JSON null for
                    // every non-Login cipher type (secure notes, cards, identities) - only a genuine
                    // Login item's "login" is actually an object. TryGetProperty throws if called on a
                    // non-object element, so this has to check ValueKind before descending into it, even
                    // though BrowseAsync filters non-Login ciphers out right after this - that filtering
                    // happens too late to protect this parse.
                    if (cipher.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.Object)
                    {
                        username = login.TryGetProperty("username", out var u) ? u.GetString() : null;
                        password = login.TryGetProperty("password", out var p) ? p.GetString() : null;
                    }
                    // Same JSON-null guard as "login": "sshKey" is null on every item that isn't an SSH Key.
                    BitwardenSyncSshKey? sshKey = null;
                    if (cipher.TryGetProperty("sshKey", out var sk) && sk.ValueKind == JsonValueKind.Object)
                    {
                        sshKey = new BitwardenSyncSshKey(
                            GetOptionalString(sk, "privateKey"), GetOptionalString(sk, "publicKey"), GetOptionalString(sk, "keyFingerprint"));
                    }
                    var folderId = GetOptionalString(cipher, "folderId");
                    var collectionIds = new List<string>();
                    if (cipher.TryGetProperty("collectionIds", out var cids) && cids.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var cid in cids.EnumerateArray())
                            if (cid.ValueKind == JsonValueKind.String) collectionIds.Add(cid.GetString()!);
                    }
                    // A live item has "deletedDate": null; a trashed one has the date it was trashed.
                    var inTrash = GetOptionalString(cipher, "deletedDate") is not null;
                    ciphers.Add(new BitwardenSyncCipher(id, type, orgId, name, username, password, itemKey, folderId, collectionIds, sshKey, inTrash));
                }
            }

            var folders = new List<BitwardenSyncFolder>();
            if (root.TryGetProperty("folders", out var folderArray) && folderArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var folder in folderArray.EnumerateArray())
                {
                    if (GetOptionalString(folder, "id") is { } folderId)
                        folders.Add(new BitwardenSyncFolder(folderId, GetOptionalString(folder, "name")));
                }
            }

            var collections = new List<BitwardenSyncCollection>();
            if (root.TryGetProperty("collections", out var collectionArray) && collectionArray.ValueKind == JsonValueKind.Array)
            {
                foreach (var collection in collectionArray.EnumerateArray())
                {
                    if (GetOptionalString(collection, "id") is { } collectionId && GetOptionalString(collection, "organizationId") is { } collectionOrgId)
                        collections.Add(new BitwardenSyncCollection(collectionId, collectionOrgId, GetOptionalString(collection, "name")));
                }
            }

            return new BitwardenSyncData(organizations, ciphers, folders, collections);
        }
    }

    /// <summary>
    /// Sends an authenticated vault API request, refreshing an expired access token once on 401 (issue #500).
    /// Locks the vault and throws <see cref="VaultUnavailableException"/> when the session cannot be refreshed
    /// or the server still rejects the refreshed token.
    /// </summary>
    private async Task<(HttpResponseMessage Response, byte[] UserKey)> SendAuthenticatedAsync(
        Func<HttpRequestMessage> buildRequest, long requestSequence, CancellationToken ct)
    {
        var (userKey, accessToken) = GetActiveSessionOrThrow();

        var resp = await SendWithBearerAsync(buildRequest, accessToken, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return (resp, userKey);

        resp.Dispose();
        (userKey, accessToken) = await RefreshAfterUnauthorizedAsync(userKey, accessToken, requestSequence, ct).ConfigureAwait(false);

        resp = await SendWithBearerAsync(buildRequest, accessToken, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.Unauthorized)
            return (resp, userKey);

        resp.Dispose();
        LockIfSameSession(userKey);
        throw CreateUnavailableException(SessionExpiredMessage);
    }

    private async Task<HttpResponseMessage> SendWithBearerAsync(
        Func<HttpRequestMessage> buildRequest, string? accessToken, CancellationToken ct)
    {
        using var request = buildRequest();
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await _http.SendAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes the in-memory access token after a 401, serialised by <see cref="_refreshLock"/> so concurrent
    /// requests share a single refresh grant. Re-persists a rotated refresh token only when this device was
    /// already remembered.
    /// </summary>
    private async Task<(byte[] UserKey, string? AccessToken)> RefreshAfterUnauthorizedAsync(
        byte[] failedUserKey, string? failedAccessToken, long requestSequence, CancellationToken ct)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            string? refreshToken;
            byte[] currentUserKey;
            lock (_sessionLock)
            {
                if (_userKey is null)
                    throw CreateUnavailableException("Bitwarden vault is not unlocked.");
                // Another call already refreshed the token (or the user re-logged in) while we waited.
                if (!ReferenceEquals(_userKey, failedUserKey) || !string.Equals(_accessToken, failedAccessToken, StringComparison.Ordinal))
                    return (_userKey, _accessToken);

                currentUserKey = _userKey;
                refreshToken = _refreshToken;
            }

            if (string.IsNullOrEmpty(refreshToken))
            {
                _logger.LogDebug("Bitwarden access token was rejected (401) and no refresh token is held; locking vault.");
                LockIfSameSession(currentUserKey);
                throw CreateUnavailableException(SessionExpiredMessage);
            }

            var (refreshed, failure, detail) = await RefreshAccessTokenAsync(refreshToken, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            if (refreshed is null)
            {
                if (failure == BitwardenAutoUnlockResult.ServerUnavailable)
                {
                    var message = detail is { Length: > 0 }
                        ? $"Could not reach the Bitwarden server at {_options.BaseUrl} to refresh the session: {detail}"
                        : $"Could not reach the Bitwarden server at {_options.BaseUrl} to refresh the session.";
                    RecordServerError(message, requestSequence);
                    throw ServerUnavailableException(message);
                }

                _logger.LogInformation("Bitwarden session refresh was refused; locking vault.");
                LockIfSameSession(currentUserKey);
                throw CreateUnavailableException(SessionExpiredMessage);
            }

            bool shouldRepersist;
            byte[] activeUserKey;
            string? activeAccessToken;
            lock (_sessionLock)
            {
                if (_userKey is null)
                    throw CreateUnavailableException("Bitwarden vault is not unlocked.");

                if (ReferenceEquals(_userKey, currentUserKey))
                {
                    _accessToken = refreshed.AccessToken;
                    if (refreshed.RefreshToken is not null)
                        _refreshToken = refreshed.RefreshToken;
                    shouldRepersist = _isDeviceRemembered && refreshed.RefreshToken is not null && refreshed.RefreshToken != refreshToken;
                }
                else
                {
                    // A password login replaced the session while the refresh was in flight; keep it.
                    shouldRepersist = false;
                }

                activeUserKey = _userKey;
                activeAccessToken = _accessToken;
            }

            if (shouldRepersist)
            {
                try
                {
                    await RememberThisDeviceAsync(ct).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    // Locked concurrently between releasing _sessionLock and writing the keychain.
                    _logger.LogDebug(ex, "Skipped re-persisting rotated Bitwarden refresh token.");
                }
            }

            return (activeUserKey, activeAccessToken);
        }
        finally
        {
            try { _refreshLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private (byte[] UserKey, string? AccessToken) GetActiveSessionOrThrow()
    {
        lock (_sessionLock)
        {
            if (_userKey is null)
                throw CreateUnavailableException("Bitwarden vault is not unlocked.");
            return (_userKey, _accessToken);
        }
    }

    private VaultUnavailableException CreateUnavailableException(string message) =>
        new(CheckStatus() == BitwardenAuthStatus.Locked ? VaultProblem.Locked : VaultProblem.LoggedOut, message);

    private static VaultUnavailableException ServerUnavailableException(string message, Exception? innerException = null) =>
        new(VaultProblem.NotRunning, message, innerException);

    /// <summary>A string property of a JSON object, or null if it's missing, JSON null, or not a string.</summary>
    private static string? GetOptionalString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The current user's 64-byte symmetric key, for decrypting personal items and their per-item keys. Throws if not logged in.</summary>
    internal byte[] GetUserKey() => _userKey ?? throw new InvalidOperationException("Not logged in.");

    /// <summary>Decrypts an EncString field with the current user's symmetric key. Throws if not logged in.</summary>
    internal string DecryptWithUserKey(string encString) =>
        BitwardenCrypto.DecryptSymmetricString(BitwardenEncString.Parse(encString), _userKey ?? throw new InvalidOperationException("Not logged in."));

    /// <summary>
    /// Resolves (and caches) the decrypted symmetric key for an organization, from its RSA-OAEP-wrapped
    /// form in the sync response's profile — needs the RSA private key from the login or sync response, so
    /// returns false if that wasn't available (neither sent one, or it couldn't be decrypted).
    /// </summary>
    internal bool TryGetOrganizationKey(BitwardenSyncData sync, string organizationId, out byte[] key)
    {
        if (_orgKeyCache.TryGetValue(organizationId, out var cached))
        {
            key = cached;
            return true;
        }

        if (_rsaPrivateKey is null)
        {
            key = [];
            return false;
        }

        var org = sync.Organizations.FirstOrDefault(o => o.Id == organizationId);
        if (org is null)
        {
            key = [];
            return false;
        }

        try
        {
            var wrappedKeyEnc = BitwardenEncString.Parse(org.WrappedKey);
            key = BitwardenCrypto.DecryptAsymmetric(wrappedKeyEnc, _rsaPrivateKey);
            _orgKeyCache[organizationId] = key;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException or NotSupportedException)
        {
            _logger.LogWarning(ex, "Could not decrypt organization {OrgId}'s key.", organizationId);
            key = [];
            return false;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _rsaPrivateKey?.Dispose();
        _refreshLock.Dispose();
    }
}
