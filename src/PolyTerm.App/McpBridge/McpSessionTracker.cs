using Microsoft.Extensions.Logging;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// The sessions open in the app, however they were opened, for the MCP tools to find by ID: each with its output
/// (<see cref="SessionEntry"/>), and which of them a <c>polyterm attach</c> has claimed.
/// </summary>
internal sealed class McpSessionTracker : IDisposable
{
    private readonly ISessionManager _sessions;
    private readonly ILogger _logger;

    private readonly Dictionary<Guid, SessionEntry> _tracked = [];
    private readonly HashSet<Guid> _attached = [];
    private readonly object _lock = new();

    public McpSessionTracker(ISessionManager sessions, ILogger logger)
    {
        _sessions = sessions;
        _logger   = logger;

        _sessions.SessionOpened += OnSessionOpened;
        _sessions.SessionClosed += OnSessionClosed;
        TerminalInput.CtrlCSent += OnCtrlCSentFromWindow;
    }

    public void Dispose()
    {
        _sessions.SessionOpened -= OnSessionOpened;
        _sessions.SessionClosed -= OnSessionClosed;
        TerminalInput.CtrlCSent -= OnCtrlCSentFromWindow;
    }

    /// <summary>
    /// Starts tracking a newly opened session: creates its output buffer, registers the buffer
    /// as an output sink on the session's terminal (if any), and subscribes to state changes so
    /// the sink can be re-registered across a reconnect (see <see cref="OnTrackedSessionStateChanged"/>).
    /// </summary>
    private void OnSessionOpened(object? sender, SessionEventArgs e)
    {
        var session   = e.Session;
        var buffer    = new TerminalOutputBuffer();
        var fbVersion = new FramebufferVersionTracker();

        // Only bumps a counter — no pixel data touched here. INativeHostChannel has no equivalent
        // change-notification event (unimplemented by any real protocol today — both VNC and RDP
        // implement IFramebufferChannel directly), so there's deliberately no native-host branch here.
        EventHandler<FramebufferRegionUpdatedEventArgs>? fbHandler = null;
        if (session.Framebuffer is { } fb)
        {
            fbHandler = (_, _) => fbVersion.Bump();
            fb.RegionUpdated += fbHandler;
        }

        var entry = new SessionEntry(session, buffer, fbVersion) { FramebufferRegionHandler = fbHandler, IsSaved = e.IsSaved };
        lock (_lock) { _tracked[session.SessionId] = entry; }

        if (session.Terminal is { } terminal)
            terminal.RegisterOutputSink(data => buffer.Append(data));

        session.StateChanged += OnTrackedSessionStateChanged;

        _logger.LogDebug("MCP bridge: tracking session {Id}", session.SessionId);
    }

    /// <summary>Stops tracking a closed session: unsubscribes from state changes and drops its buffer.</summary>
    private void OnSessionClosed(object? sender, SessionEventArgs e)
    {
        e.Session.StateChanged -= OnTrackedSessionStateChanged;

        SessionEntry? entry;
        lock (_lock)
        {
            _tracked.Remove(e.Session.SessionId, out entry);
            _attached.Remove(e.Session.SessionId);
        }

        entry?.ShellClosed();

        if (entry?.FramebufferRegionHandler is not null && e.Session.Framebuffer is { } fb)
            fb.RegionUpdated -= entry.FramebufferRegionHandler;

        _logger.LogDebug("MCP bridge: dropped session {Id}", e.Session.SessionId);
    }

    // Auto-reconnect swaps in a new ITerminalChannel instance; re-subscribe the buffer
    // to it so recording doesn't silently go stale after the session recovers.
    /// <summary>
    /// Re-registers the session's output buffer as a sink on the session's (new) terminal channel
    /// when a session transitions Reconnecting → Connected. This is necessary because SSH
    /// auto-reconnect replaces <see cref="IProtocolSession.Terminal"/> with a brand-new
    /// <c>SshTerminalChannel</c> instance — the buffer's original sink registration was on the old,
    /// now-discarded channel, so without this it would silently stop receiving output after a
    /// successful reconnect even though the session itself recovers normally.
    /// </summary>
    private void OnTrackedSessionStateChanged(object? sender, SessionStateChangedEventArgs e)
    {
        // No framebuffer branch: VNC keeps the same IFramebufferChannel when it reconnects, and RDP doesn't
        // reconnect. A protocol that swaps the channel would need RegionUpdated subscribed again here.
        var reconnected = e.Previous == SessionState.Reconnecting && e.Current == SessionState.Connected;
        if (!reconnected && e.Current != SessionState.Reconnecting) return;
        if (sender is not IProtocolSession session) return;

        SessionEntry? entry;
        lock (_lock) { _tracked.TryGetValue(session.SessionId, out entry); }

        // The shell the running command was in went with the old connection.
        if (!reconnected)
        {
            entry?.ShellReplaced();
            return;
        }

        if (entry is null || session.Terminal is not { } terminal) return;

        terminal.RegisterOutputSink(data => entry.Buffer.Append(data));
    }

    private void OnCtrlCSentFromWindow(ITerminalChannel channel)
    {
        SessionEntry? entry;
        lock (_lock) { entry = _tracked.Values.FirstOrDefault(e => ReferenceEquals(e.Session.Terminal, channel)); }
        entry?.NoteCtrlC();
    }

    /// <summary>Looks up a tracked session by its string session ID, or throws if it's not (or no longer) tracked.</summary>
    public SessionEntry GetEntry(string sessionId)
    {
        var id = Guid.Parse(sessionId);
        lock (_lock)
        {
            return _tracked.TryGetValue(id, out var entry)
                ? entry
                : throw new KeyNotFoundException(
                    $"Session '{sessionId}' not found. Use session_list to get current session IDs.");
        }
    }

    /// <summary>As <see cref="GetEntry"/>, or null if the session ID is missing or unknown.</summary>
    public SessionEntry? TryGetEntry(string? sessionId)
    {
        if (!Guid.TryParse(sessionId, out var id)) return null;
        lock (_lock) { return _tracked.GetValueOrDefault(id); }
    }

    /// <summary>Resolves a tracked session's profile name for the audit log, or null if the session id is missing/unknown (e.g. connection_open, which has no session yet at call time).</summary>
    public string? TryGetProfileName(string? sessionId)
    {
        if (sessionId is null || !Guid.TryParse(sessionId, out var id)) return null;
        lock (_lock) { return _tracked.TryGetValue(id, out var entry) ? entry.Session.Profile.Name : null; }
    }

    /// <summary>The sessions tracked now.</summary>
    public IProtocolSession[] GetSessions()
    {
        lock (_lock) { return [.. _tracked.Values.Select(e => e.Session)]; }
    }

    /// <summary>Claims a session for one <c>polyterm attach</c>, until <see cref="Detach"/> or the session closes. False if another has it.</summary>
    public bool TryAttach(Guid sessionId)
    {
        lock (_lock) { return _attached.Add(sessionId); }
    }

    /// <summary>Releases a claim. Does nothing if there is none.</summary>
    public void Detach(Guid sessionId)
    {
        lock (_lock) { _attached.Remove(sessionId); }
    }
}
