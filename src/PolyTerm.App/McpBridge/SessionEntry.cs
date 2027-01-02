using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>An open session as the MCP tools see it, with its output. <see cref="McpSessionTracker"/> keeps one for each.</summary>
internal sealed record SessionEntry(IProtocolSession Session, TerminalOutputBuffer Buffer, FramebufferVersionTracker FramebufferVersion)
{
    /// <summary>
    /// The delegate subscribed to <c>Session.Framebuffer.RegionUpdated</c> in <see cref="McpSessionTracker"/>,
    /// kept here so it can unsubscribe the exact same instance. Null for
    /// sessions with no framebuffer capability.
    /// </summary>
    public EventHandler<FramebufferRegionUpdatedEventArgs>? FramebufferRegionHandler { get; init; }

    /// <summary><see cref="SessionEventArgs.IsSaved"/> from the event that announced the session.</summary>
    public required bool IsSaved { get; init; }

    /// <summary>
    /// The session's shell as identified by <c>terminal_execute</c>'s probe; null until probed, and reset when a
    /// command may have switched shells or a marker never arrived.
    /// </summary>
    public ShellKind? Shell { get; set; }

    /// <summary>What has been left out of the audit log in this session, to leave it out again (issue #831).</summary>
    public KnownSecrets HiddenInLog { get; } = new();

    private int _ctrlCs;

    /// <summary>How many times a client, or someone at the window, has sent Ctrl+C.</summary>
    public int CtrlCs => Volatile.Read(ref _ctrlCs);

    public void NoteKeys(string keys)
    {
        if (keys.Contains('\x03')) NoteCtrlC();
    }

    public void NoteCtrlC() => Interlocked.Increment(ref _ctrlCs);

    private TaskCompletionSource<string> _lost = new();

    /// <summary>Completes, saying why, when what's running in the session's shell now can't be followed any more.</summary>
    public Task<string> ShellLost => Volatile.Read(ref _lost).Task;

    /// <summary>The connection dropped, so the shell is gone. Reconnecting starts another.</summary>
    public void ShellReplaced() => Interlocked.Exchange(ref _lost, new()).TrySetResult("connection_lost");

    /// <summary>The session closed, for good.</summary>
    public void ShellClosed() => Volatile.Read(ref _lost).TrySetResult("session_closed");
}
