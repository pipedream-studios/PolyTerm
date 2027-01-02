using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine.HostKeyPolicy;

namespace PolyTerm.Engine;

/// <summary>
/// Owns the lifetime of every open <see cref="IProtocolSession"/>: resolves profiles and their
/// credentials, builds the <see cref="SessionContext"/> handed to protocol modules, tracks
/// sessions in memory keyed by session ID, and removes them automatically when they close or
/// fault. All access to the in-memory session table is synchronized with a single lock.
/// </summary>
internal sealed class SessionManager : ISessionManager
{
    private readonly IProtocolRegistry _registry;
    private readonly IProfileStore _profiles;
    private readonly IEnumerable<ICredentialProvider> _credentialProviders;
    private readonly IHostKeyPolicy _hostKeyPolicy;
    private readonly ILogger<SessionManager> _logger;
    private readonly IEnumerable<UnavailableCredentialProvider> _unavailableProviders;
    private readonly KnownSecrets? _knownSecrets;

    private readonly Dictionary<Guid, IProtocolSession> _sessions = [];
    private readonly object _lock = new();

    // Sessions CloseAsync has been asked to end, so SessionClosed can say it was asked for (issue #351). Under _lock.
    private readonly HashSet<Guid> _closeRequested = [];

    public SessionManager(
        IProtocolRegistry registry,
        IProfileStore profiles,
        IEnumerable<ICredentialProvider> credentialProviders,
        IHostKeyPolicy hostKeyPolicy,
        ILogger<SessionManager> logger,
        IEnumerable<UnavailableCredentialProvider>? unavailableProviders = null,
        KnownSecrets? knownSecrets = null)
    {
        _knownSecrets = knownSecrets;
        _unavailableProviders = unavailableProviders ?? [];
        _registry = registry;
        _profiles = profiles;
        _credentialProviders = credentialProviders;
        _hostKeyPolicy = hostKeyPolicy;
        _logger = logger;
    }

    /// <summary>Snapshot of all sessions currently tracked as open (taken under the internal lock).</summary>
    public IReadOnlyCollection<IProtocolSession> ActiveSessions
    {
        get { lock (_lock) { return [.. _sessions.Values]; } }
    }

    /// <summary>Raised synchronously, on the caller's thread, immediately after a session connects successfully.</summary>
    public event EventHandler<SessionEventArgs>? SessionOpened;

    /// <summary>
    /// Raised synchronously from the protocol session's <c>StateChanged</c> callback when a
    /// tracked session transitions to <see cref="SessionState.Closed"/> or <see cref="SessionState.Faulted"/>.
    /// The session has already been removed from <see cref="ActiveSessions"/> by the time this fires.
    /// </summary>
    public event EventHandler<SessionEventArgs>? SessionClosed;

    /// <summary>
    /// Opens a session for a saved profile, resolving it (with inheritance) from the profile store first.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No profile with <paramref name="profileId"/> exists.</exception>
    /// <exception cref="InvalidOperationException">The profile's protocol ID is not registered, or its jump-host chain contains a cycle.</exception>
    public async Task<IProtocolSession> OpenAsync(Guid profileId, CancellationToken ct = default)
    {
        var profile = await _profiles.ResolveAsync(profileId, ct).ConfigureAwait(false);
        _logger.LogInformation("Opening session for profile {ProfileId} ({Protocol})", profileId, profile.ProtocolId);
        return await OpenCoreAsync(profile, login: null, passphrases: null, isSaved: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a session for a saved profile, signing in with <paramref name="login"/> instead of the profile's
    /// username, domain and credential (issue #412). The stored profile isn't changed.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No profile with <paramref name="profileId"/> exists.</exception>
    /// <exception cref="InvalidOperationException">The profile's protocol ID is not registered, or its jump-host chain contains a cycle.</exception>
    public async Task<IProtocolSession> OpenWithLoginAsync(Guid profileId, TypedLogin login, CancellationToken ct = default)
    {
        var profile = await _profiles.ResolveAsync(profileId, ct).ConfigureAwait(false);
        _logger.LogInformation("Opening session for profile {ProfileId} ({Protocol}) with a typed login", profileId, profile.ProtocolId);
        return await OpenCoreAsync(WithLogin(profile, login), login, passphrases: null, isSaved: true, ct).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<IProtocolSession> OpenWithKeyPassphrasesAsync(
        Guid profileId, TypedKeyPassphrases passphrases, TypedLogin? login, CancellationToken ct = default)
    {
        var profile = await _profiles.ResolveAsync(profileId, ct).ConfigureAwait(false);
        _logger.LogInformation("Opening session for profile {ProfileId} ({Protocol}) with typed key passphrases", profileId, profile.ProtocolId);
        return await OpenCoreAsync(login is null ? profile : WithLogin(profile, login), login, passphrases, isSaved: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A copy of <paramref name="profile"/> whose username and domain settings are <paramref name="login"/>'s.
    /// They have to be replaced, not just the credential: a profile's username setting wins over its
    /// credential's username (<see cref="UsernameResolver"/>), and protocols read the domain from the settings.
    /// Other settings such as <c>privateKeyPath</c> are kept so servers requiring both a key and a password
    /// (for example <c>AuthenticationMethods publickey,password</c>) still receive the key.
    /// </summary>
    private static ConnectionProfile WithLogin(ConnectionProfile profile, TypedLogin login)
    {
        var copy = profile.Clone();
        SetOrRemove("username", login.Username);
        SetOrRemove("domain", login.Domain);
        return copy;

        void SetOrRemove(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) copy.Settings.Remove(key);
            else copy.Settings[key] = JsonSerializer.SerializeToElement(value);
        }
    }

    /// <summary>
    /// Opens a session from a transient (unsaved) profile, bypassing the profile store entirely.
    /// Used for local shell tabs and quick-connect flows where no vault entry exists.
    /// </summary>
    public Task<IProtocolSession> OpenDirectAsync(ConnectionProfile profile, CancellationToken ct = default)
    {
        _logger.LogInformation("Opening direct session ({Protocol})", profile.ProtocolId);
        return OpenCoreAsync(profile, login: null, passphrases: null, isSaved: false, ct);
    }

    /// <summary>
    /// Opens a session from a transient (unsaved) profile, signing in with <paramref name="login"/>
    /// (issues #555, #556). The supplied profile isn't modified.
    /// </summary>
    public Task<IProtocolSession> OpenDirectWithLoginAsync(ConnectionProfile profile, TypedLogin login, CancellationToken ct = default)
    {
        _logger.LogInformation("Opening direct session ({Protocol}) with a typed login", profile.ProtocolId);
        return OpenCoreAsync(WithLogin(profile, login), login, passphrases: null, isSaved: false, ct);
    }

    /// <inheritdoc/>
    public Task<IProtocolSession> OpenDirectWithKeyPassphrasesAsync(
        ConnectionProfile profile, TypedKeyPassphrases passphrases, TypedLogin? login, CancellationToken ct = default)
    {
        _logger.LogInformation("Opening direct session ({Protocol}) with typed key passphrases", profile.ProtocolId);
        return OpenCoreAsync(login is null ? profile : WithLogin(profile, login), login, passphrases, isSaved: false, ct);
    }

    /// <summary>
    /// Resolves the profile's protocol descriptor, credential, and jump-host chain, then creates
    /// and connects the session.
    /// </summary>
    /// <remarks>
    /// Credential lifetime contract: <paramref name="profile"/>'s credential and every jump hop's
    /// credential are resolved exactly once up front, handed to the protocol synchronously via
    /// <see cref="SessionContext"/> for the initial <c>ConnectAsync</c> call, and then always
    /// disposed in the <c>finally</c> block below — regardless of whether the connect succeeded,
    /// failed, or threw. Protocols must not retain references to <see cref="SessionContext.Credential"/>
    /// or <see cref="SessionContext.JumpChain"/> credentials beyond the initial connect.
    /// <para/>
    /// For protocols that support <see cref="ProtocolCapabilities.Reconnect"/>, the context's
    /// <see cref="SessionContext.RefreshCredentialsAsync"/> closure captures <paramref name="profile"/>
    /// and the resolved jump-chain profiles (not their credentials) and re-resolves fresh, single-use
    /// credential material on each reconnect attempt; the delegate's caller owns disposing what it returns.
    /// <para/>
    /// With a <paramref name="login"/>, its credential material takes the place of <paramref name="profile"/>'s
    /// (jump hops still resolve their own), and there's no refresh delegate: that would mean keeping the typed
    /// password. The same goes for typed <paramref name="passphrases"/>, which the session gets a copy of that's
    /// cleared with the credentials.
    /// </remarks>
    private async Task<IProtocolSession> OpenCoreAsync(
        ConnectionProfile profile, TypedLogin? login, TypedKeyPassphrases? passphrases, bool isSaved, CancellationToken ct)
    {
        var descriptor = _registry.Find(profile.ProtocolId)
            ?? throw new InvalidOperationException($"Unknown protocol '{profile.ProtocolId}'.");

        var credential = login is null
            ? await ResolveCredentialAsync(profile, ct).ConfigureAwait(false)
            : new CredentialMaterial { Username = login.Username, Secret = Encoding.UTF8.GetBytes(login.Password) };
        if (login is not null) _knownSecrets?.Add(login.Password);
        foreach (var passphrase in passphrases?.Given ?? []) _knownSecrets?.Add(passphrase);
        var chainProfiles = await ResolveJumpChainAsync(profile, ct).ConfigureAwait(false);
        var jumpChain = new List<JumpHopContext>();
        var sessionPassphrases = passphrases?.Copy();
        try
        {
            foreach (var hop in chainProfiles)
            {
                var hopCredential = await ResolveCredentialAsync(hop, ct).ConfigureAwait(false);
                jumpChain.Add(new JumpHopContext { Profile = hop, Credential = hopCredential });
            }

            var ctx = new SessionContext
            {
                SessionId     = Guid.NewGuid(),
                Profile       = profile,
                Credential    = credential,
                SavedCredentialAsync = login is null ? null : sct => ResolveCredentialAsync(profile, sct),
                KeyPassphrases = sessionPassphrases,
                JumpChain     = jumpChain,
                HostKeyPolicy = new CallerContextHostKeyPolicy(_hostKeyPolicy),
                ApplicationStopping = ct,
                RefreshCredentialsAsync = login is not null || passphrases is not null ? null : async rct =>
                {
                    var freshCredential = await ResolveCredentialAsync(profile, rct).ConfigureAwait(false);
                    var freshChain = new List<JumpHopContext>();
                    foreach (var hop in chainProfiles)
                    {
                        var hopCred = await ResolveCredentialAsync(hop, rct).ConfigureAwait(false);
                        freshChain.Add(new JumpHopContext { Profile = hop, Credential = hopCred });
                    }
                    return new ReconnectCredentials { Credential = freshCredential, JumpChain = freshChain };
                },
            };

            var session = descriptor.CreateSession(ctx);
            session.StateChanged += OnSessionStateChanged;

            lock (_lock) { _sessions[session.SessionId] = session; }

            try
            {
                await session.ConnectAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                lock (_lock) { _sessions.Remove(session.SessionId); }
                throw;
            }

            SessionOpened?.Invoke(this, new SessionEventArgs { Session = session, IsSaved = isSaved });
            return session;
        }
        finally
        {
            credential?.Dispose();
            sessionPassphrases?.Clear();
            foreach (var hop in jumpChain)
                hop.Credential?.Dispose();
        }
    }

    private async Task<CredentialMaterial?> ResolveCredentialAsync(ConnectionProfile profile, CancellationToken ct)
    {
        if (profile.Credential is not { } credRef) return null;

        var provider = _credentialProviders.FirstOrDefault(p => p.ProviderId == credRef.ProviderId)
            ?? throw new InvalidOperationException(
                _unavailableProviders.FirstOrDefault(p => p.ProviderId == credRef.ProviderId)?.Reason
                ?? $"No credential provider '{credRef.ProviderId}'.");
        var material = await provider.ResolveAsync(credRef, ct).ConfigureAwait(false);
        if (material?.Secret is { } secret) _knownSecrets?.AddUtf8(secret);
        return material;
    }

    /// <summary>
    /// Walks <paramref name="profile"/>'s jump-host references up to the root, returning the
    /// resolved chain ordered outermost-bastion-first (i.e. connection order — the opposite of
    /// the nearest-hop-first reference order stored on each profile).
    /// </summary>
    /// <exception cref="InvalidOperationException">The chain revisits a profile already seen, i.e. a cycle.</exception>
    private async Task<List<ConnectionProfile>> ResolveJumpChainAsync(ConnectionProfile profile, CancellationToken ct)
    {
        var chain = new List<ConnectionProfile>();
        var visited = new HashSet<Guid> { profile.Id };
        var current = profile;

        while (current.Settings.GetJumpHostProfileId() is { } hopId)
        {
            if (!visited.Add(hopId))
                throw new InvalidOperationException("Jump host chain contains a cycle.");

            current = await _profiles.ResolveAsync(hopId, ct).ConfigureAwait(false);
            chain.Add(current);
        }

        chain.Reverse(); // reference order is nearest-hop-first; connection order is outermost-first
        return chain;
    }

    /// <summary>
    /// Gracefully disconnects the session with the given id, if still tracked. No-op if the id is
    /// unknown (e.g. already closed). The session is removed from <see cref="ActiveSessions"/> via
    /// the usual <see cref="OnSessionStateChanged"/> callback once it reaches <see cref="SessionState.Closed"/>.
    /// </summary>
    public async Task CloseAsync(Guid sessionId, CancellationToken ct = default)
    {
        IProtocolSession? session;
        lock (_lock) { _sessions.TryGetValue(sessionId, out session); }

        if (session is null) return;

        lock (_lock) { _closeRequested.Add(sessionId); }
        await session.DisconnectAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends the same input bytes, concurrently, to every listed session that is connected, has a
    /// <see cref="IProtocolSession.Terminal"/> and whose protocol declares
    /// <see cref="ProtocolCapabilities.InputBroadcast"/>. A session that is reconnecting misses it. Unknown session ids and all other sessions are
    /// silently skipped. Filtering here means no caller can broadcast into a protocol that opted out.
    /// </summary>
    public async Task BroadcastInputAsync(ReadOnlyMemory<byte> data, IEnumerable<Guid> sessionIds, CancellationToken ct = default)
    {
        ITerminalChannel[] targets;
        lock (_lock)
        {
            targets = sessionIds
                .Select(id => _sessions.TryGetValue(id, out var s) ? s : null)
                .Select(BroadcastTerminal)
                .OfType<ITerminalChannel>()
                .ToArray();
        }

        var tasks = targets.Select(t => t.SendInputAsync(data, ct).AsTask());
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public bool AcceptsBroadcast(Guid sessionId)
    {
        lock (_lock) return _sessions.TryGetValue(sessionId, out var session) && BroadcastTerminal(session) is not null;
    }

    /// <summary>The terminal broadcast input to this session goes to, or null if it takes none.</summary>
    private ITerminalChannel? BroadcastTerminal(IProtocolSession? session) =>
        session is { State: SessionState.Connected }
        && _registry.Find(session.Profile.ProtocolId) is { } descriptor
        && descriptor.Capabilities.HasFlag(ProtocolCapabilities.InputBroadcast)
            ? session.Terminal
            : null;

    private void OnSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        if (sender is not IProtocolSession session) return;

        if (e.Current is SessionState.Closed or SessionState.Faulted)
        {
            bool requested;
            lock (_lock)
            {
                _sessions.Remove(session.SessionId);
                requested = _closeRequested.Remove(session.SessionId);
            }
            SessionClosed?.Invoke(this, new SessionEventArgs { Session = session, EndedByRequest = requested });
            _logger.LogInformation("Session {SessionId} closed (state={State})", session.SessionId, e.Current);
        }
    }
}
