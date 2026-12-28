using System.Reflection;

namespace PolyTerm.Mcp;

/// <summary>
/// The names and numbers MCP defines. The specification calls revisions with an <c>initialize</c> handshake
/// "legacy" and later ones, where every request says its own version in <c>_meta</c>, "modern".
/// </summary>
internal static class McpProtocol
{
    /// <summary>Modern revisions this server speaks, the preferred one first.</summary>
    public static readonly string[] ModernVersions = ["2026-07-28"];

    /// <summary>
    /// What <c>initialize</c> answers when it can't agree to the version asked for. The specification suggests the
    /// latest one instead, but every client that connects today accepts this one, because it was the only answer.
    /// </summary>
    public const string FallbackLegacyVersion = "2024-11-05";

    /// <summary>
    /// Legacy revisions <c>initialize</c> agrees to. For a server with only tools they need nothing different from
    /// each other. 2025-03-26 is left out: it's the one revision that makes servers accept batches.
    /// </summary>
    public static readonly string[] LegacyVersions = [FallbackLegacyVersion, "2025-06-18", "2025-11-25"];

    public const string VersionKey            = "io.modelcontextprotocol/protocolVersion";
    public const string ClientInfoKey         = "io.modelcontextprotocol/clientInfo";
    public const string ClientCapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    public const string ServerInfoKey         = "io.modelcontextprotocol/serverInfo";

    /// <summary>The <c>resultType</c> of an ordinary, finished result.</summary>
    public const string CompleteResult = "complete";

    /// <summary>This server's name and version, for <c>initialize</c> and the <c>_meta</c> of modern results.</summary>
    public static readonly object ServerInfo = new { name = "PolyTerm", version = BuildVersion() };

    // The build can add "+<commit>" to the version.
    private static string BuildVersion() =>
        typeof(McpProtocol).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion.Split('+')[0] ?? "0.0.0";
}

/// <summary>JSON-RPC and MCP error codes.</summary>
internal static class McpErrorCode
{
    public const int ParseError     = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams  = -32602;
    public const int InternalError  = -32603;

    /// <summary>A tool that failed, for legacy clients only. Modern ones get a result with <c>isError</c>.</summary>
    public const int LegacyToolFailure = -32000;

    public const int MissingRequiredClientCapability = -32021;
    public const int UnsupportedProtocolVersion      = -32022;
}

/// <summary>Thrown to answer a request with this exact JSON-RPC error.</summary>
internal sealed class McpException(int code, string message, object? data = null) : Exception(message)
{
    public int Code { get; } = code;

    /// <summary>The error's <c>data</c>, left out if null.</summary>
    public object? ErrorData { get; } = data;
}
