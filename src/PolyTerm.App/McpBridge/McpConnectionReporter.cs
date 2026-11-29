namespace PolyTerm.App.McpBridge;

/// <summary>
/// Tells the main window about the connections <see cref="McpBridgeService"/> opens, so the person using the app
/// sees them in progress and sees why one failed (issue #358). A session that never connects raises no
/// <see cref="Engine.ISessionManager.SessionOpened"/>, so the window can't learn this from the session manager.
/// One instance is shared by the bridge and the window, so that neither needs to know about the other.
/// </summary>
public sealed class McpConnectionReporter
{
    /// <summary>Set by the window. Shows a connection as in progress until the result is disposed.</summary>
    public Func<string, IDisposable>? BeginConnecting { get; set; }

    /// <summary>Raised with the message to show when a connection fails. May be raised on any thread.</summary>
    public event EventHandler<string>? ConnectionFailed;

    /// <summary>Marks a connection to <paramref name="name"/> as in progress; dispose the result when it finishes. Null if no window is listening.</summary>
    internal IDisposable? Connecting(string name) => BeginConnecting?.Invoke(name);

    /// <summary>Reports that connecting to <paramref name="name"/> failed with <paramref name="error"/>.</summary>
    internal void Failed(string name, string error) =>
        ConnectionFailed?.Invoke(this, $"MCP: couldn't connect to '{name}': {error}");
}
