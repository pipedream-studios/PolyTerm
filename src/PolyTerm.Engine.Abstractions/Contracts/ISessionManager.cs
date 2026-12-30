namespace PolyTerm.Engine;

/// <summary>
/// Owns the lifetime of every open <see cref="IProtocolSession"/>: resolves the profile (with folder
/// inheritance) and its credentials, selects the protocol from the registry, and tracks active sessions
/// so the App only ever holds sessions by interface.
/// </summary>
public interface ISessionManager
{
    /// <summary>Sessions currently tracked (not yet <see cref="SessionState.Closed"/> or <see cref="SessionState.Faulted"/>).</summary>
    IReadOnlyCollection<IProtocolSession> ActiveSessions { get; }

    /// <summary>Fires once a session has connected successfully.</summary>
    event EventHandler<SessionEventArgs> SessionOpened;

    /// <summary>Fires when a session reaches <see cref="SessionState.Closed"/> or <see cref="SessionState.Faulted"/>.</summary>
    event EventHandler<SessionEventArgs> SessionClosed;

    /// <summary>Resolves the saved profile by id (applying folder inheritance) and connects it.</summary>
    Task<IProtocolSession> OpenAsync(Guid profileId, CancellationToken ct = default);

    /// <summary>
    /// Like <see cref="OpenAsync"/>, but signs in with <paramref name="login"/>: its username, password and domain
    /// replace the connection's own, and the saved credential isn't looked up. Nothing is saved, and the session
    /// gets no credentials to reconnect with.
    /// </summary>
    Task<IProtocolSession> OpenWithLoginAsync(Guid profileId, TypedLogin login, CancellationToken ct = default);

    /// <summary>
    /// Opens a session from a transient (unsaved) profile. Used for local shell tabs
    /// and quick-connect flows where no vault entry exists.
    /// </summary>
    Task<IProtocolSession> OpenDirectAsync(ConnectionProfile profile, CancellationToken ct = default);

    /// <summary>
    /// Like <see cref="OpenDirectAsync"/>, but signs in with <paramref name="login"/>: its username, password and
    /// domain replace any on <paramref name="profile"/> (issues #555, #556). Nothing is saved, and the session
    /// gets no credentials to reconnect with.
    /// </summary>
    Task<IProtocolSession> OpenDirectWithLoginAsync(ConnectionProfile profile, TypedLogin login, CancellationToken ct = default);

    /// <summary>
    /// Like <see cref="OpenAsync"/>, or <see cref="OpenWithLoginAsync"/> if there's a <paramref name="login"/>, with
    /// passphrases the user typed for SSH key files (issue #858). They aren't saved or kept, so the session gets
    /// nothing to reconnect with.
    /// </summary>
    Task<IProtocolSession> OpenWithKeyPassphrasesAsync(Guid profileId, TypedKeyPassphrases passphrases, TypedLogin? login, CancellationToken ct = default);

    /// <summary>As <see cref="OpenWithKeyPassphrasesAsync"/>, for a transient (unsaved) profile.</summary>
    Task<IProtocolSession> OpenDirectWithKeyPassphrasesAsync(ConnectionProfile profile, TypedKeyPassphrases passphrases, TypedLogin? login, CancellationToken ct = default);

    /// <summary>Gracefully disconnects the session with the given id, if still tracked.</summary>
    Task CloseAsync(Guid sessionId, CancellationToken ct = default);

    /// <summary>
    /// Whether <see cref="BroadcastInputAsync"/> would send to this session now: it is open and connected, has a
    /// <see cref="IProtocolSession.Terminal"/>, and its protocol declares <see cref="ProtocolCapabilities.InputBroadcast"/>.
    /// </summary>
    bool AcceptsBroadcast(Guid sessionId);

    /// <summary>Sends the same input bytes to every listed session that <see cref="AcceptsBroadcast"/>, skipping the rest — the multi-exec/broadcast primitive.</summary>
    Task BroadcastInputAsync(ReadOnlyMemory<byte> data, IEnumerable<Guid> sessionIds, CancellationToken ct = default);
}
