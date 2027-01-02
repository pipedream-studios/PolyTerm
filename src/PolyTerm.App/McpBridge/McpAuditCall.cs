using PolyTerm.App.McpBridge.Approval;

namespace PolyTerm.App.McpBridge;

/// <summary>A call whose start is in the audit log, collecting what its end entry will say (issue #831).</summary>
internal sealed class McpAuditCall(McpAuditLogger log, string tool, string? sessionId, string? profile, McpCallSecrets? secrets = null)
{
    private static readonly AsyncLocal<McpAuditCall?> CurrentCall = new();
    private int _ended;

    /// <summary>
    /// The call that the calling code runs for, so that an approval is recorded with its call without every tool
    /// passing it along. Setting it lasts until the async method that did so returns.
    /// </summary>
    public static McpAuditCall? Current
    {
        get => CurrentCall.Value;
        set => CurrentCall.Value = value;
    }

    /// <summary>Ties the two entries together, and the app log's "MCP approval" line to them.</summary>
    public string Id { get; } = Guid.NewGuid().ToString("N")[..12];

    public string Tool { get; } = tool;
    public string? SessionId { get; private set; } = sessionId;
    public string? Profile { get; private set; } = profile;

    /// <summary>Null if nothing was decided: the tool needs no approval, or the call ended while waiting for it.</summary>
    public ApprovalDecision? Approval { get; private set; }

    /// <summary>How the command went, for <c>terminal_execute</c>.</summary>
    public TerminalExecuteResult? Command { get; set; }

    public void Decided(ApprovalDecision decision, string connection)
    {
        Approval = decision;
        Profile ??= connection;
    }

    /// <summary>The session that a <c>connection_open</c> opened, which later entries are about.</summary>
    public void Opened(string sessionId, string connection) => (SessionId, Profile) = (sessionId, connection);

    /// <summary>Writes the end entry, the first time.</summary>
    public void End(bool success, string? error = null)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            log.WriteEnd(this, success, error is null || secrets is null ? error : secrets.Hide(error));
    }
}
