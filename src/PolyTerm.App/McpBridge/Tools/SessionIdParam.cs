using System.Text.Json;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>The parameter that says which session a call is for.</summary>
internal static class SessionIdParam
{
    private static readonly string[] Names = ["session_id", "id"];

    /// <summary>
    /// Extracts the session ID param if present, for audit-log correlation and profile lookup. Accepts
    /// "id" as an alias for "session_id": some MCP proxy layers strip a literal "session_id" argument
    /// before it reaches the server, and "id" matches what session_list returns.
    /// </summary>
    public static string? TryGet(JsonElement @params)
    {
        if (@params.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in Names)
        {
            if (@params.TryGetProperty(name, out var s) && s.ValueKind == JsonValueKind.String)
                return s.GetString();
        }
        return null;
    }

    /// <summary>Reads the required session ID param ("session_id", or its alias "id"), with a clear error if neither is present.</summary>
    public static string Get(JsonElement @params) =>
        TryGet(@params)
        ?? throw new InvalidOperationException("Missing required parameter 'session_id' (alias: 'id').");
}
