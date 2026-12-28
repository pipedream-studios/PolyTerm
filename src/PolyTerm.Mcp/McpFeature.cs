namespace PolyTerm.Mcp;

/// <summary>
/// Answers one method. The result is written as the handler returned it to a legacy client. For a modern one,
/// <see cref="McpServer"/> adds <c>resultType</c> ("complete", unless the handler set another), the server's
/// identity in <c>_meta</c> (a <c>Dictionary&lt;string, object?&gt;</c> if the handler sets it) and the cache hints.
/// Throw <see cref="McpException"/> to answer with a particular error.
/// </summary>
internal delegate Task<Dictionary<string, object?>> McpHandler(McpRequestContext request, CancellationToken ct);

/// <summary>How long a modern client may keep a result, and whether it's the same for every user.</summary>
internal sealed record McpCacheHint(TimeSpan TimeToLive, bool Public);

/// <summary>A method and, for the ones the specification says are cacheable, its cache hint.</summary>
internal sealed record McpMethod(McpHandler Handle, McpCacheHint? Cache = null);

/// <summary>
/// Something the server offers: its methods, with the capabilities and extensions that tell clients about them.
/// All of them are listed in <see cref="McpServer"/>'s constructor, so what's advertised and what's answered
/// can't differ.
/// </summary>
internal sealed class McpFeature
{
    /// <summary>Core capabilities, by name ("tools"), with their settings.</summary>
    public Dictionary<string, object> Capabilities { get; init; } = [];

    /// <summary>Protocol extensions, by identifier, with their settings. Legacy clients aren't told about these.</summary>
    public Dictionary<string, object> Extensions { get; init; } = [];

    public Dictionary<string, McpMethod> Methods { get; init; } = [];

    /// <summary>Whether legacy clients get this too. If not, its methods don't exist for them.</summary>
    public bool ForLegacyClients { get; init; }
}
