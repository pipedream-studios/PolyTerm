using System.Text.Json;

namespace PolyTerm.App.McpBridge;

/// <summary>One request read from the pipe, with the connection it was for as it arrived, for the audit log.</summary>
internal sealed record PendingCall(int Id, string Method, JsonElement Params, string? SessionId, string? Profile)
{
    /// <summary>
    /// Whether the call may be answered with a task (issue #825). It's beside <c>params</c> in the request, not in
    /// them, because an agent chooses those and only the MCP client can say that it understands tasks.
    /// </summary>
    public bool AllowTask { get; init; }
}
