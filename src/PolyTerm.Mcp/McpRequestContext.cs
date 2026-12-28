using System.Text.Json;

namespace PolyTerm.Mcp;

/// <summary>
/// One request, with what its client said about itself. A modern client says it in every request, and the server
/// mustn't remember it from an earlier one, so handlers get it from here.
/// <para/>
/// The <see cref="JsonElement"/>s are only valid until the request is answered. <see cref="JsonElement.Clone"/>
/// anything that has to outlive it.
/// </summary>
internal sealed class McpRequestContext
{
    private readonly JsonElement _capabilities;

    private McpRequestContext(string method, JsonElement @params, string? version, JsonElement capabilities)
    {
        Method        = method;
        Params        = @params;
        Version       = version;
        _capabilities = capabilities;
    }

    public string Method { get; }

    /// <summary>The request's <c>params</c>, whatever kind of JSON the client sent. Undefined if there were none.</summary>
    public JsonElement Params { get; }

    /// <summary>The modern revision this request uses, or null for a legacy client.</summary>
    public string? Version { get; }

    public bool IsModern => Version is not null;

    /// <summary>
    /// Whether the client declared this extension, with its settings object. Always false for a legacy client.
    /// </summary>
    public bool SupportsExtension(string id, out JsonElement settings)
    {
        settings = default;
        return _capabilities.ValueKind == JsonValueKind.Object
            && _capabilities.TryGetProperty("extensions", out var extensions)
            && extensions.ValueKind == JsonValueKind.Object
            && extensions.TryGetProperty(id, out settings)
            && settings.ValueKind == JsonValueKind.Object;
    }

    /// <inheritdoc cref="SupportsExtension(string, out JsonElement)"/>
    public bool SupportsExtension(string id) => SupportsExtension(id, out _);

    /// <summary>For a request that makes no sense without the extension.</summary>
    /// <exception cref="McpException">The client didn't declare it.</exception>
    public void RequireExtension(string id)
    {
        if (SupportsExtension(id)) return;
        throw new McpException(McpErrorCode.MissingRequiredClientCapability,
            $"{Method} needs the client to support the {id} extension",
            new { requiredCapabilities = new { extensions = new Dictionary<string, object> { [id] = new { } } } });
    }

    /// <summary>
    /// Works out which kind of client sent <paramref name="request"/>, and checks what a modern one has to send.
    /// Anything without modern <c>_meta</c> is served as a legacy request, with or without a handshake before it,
    /// as this server always has. <c>initialize</c> is legacy by definition, <c>server/discover</c> modern.
    /// </summary>
    /// <exception cref="McpException">A modern request is malformed, or its version isn't supported.</exception>
    public static McpRequestContext Read(string method, JsonElement request)
    {
        request.TryGetProperty("params", out var @params);
        var meta = Property(@params, "_meta");
        var version      = Property(meta, McpProtocol.VersionKey);
        var capabilities = Property(meta, McpProtocol.ClientCapabilitiesKey);

        var modern = method == "server/discover"
            || (method != "initialize"
                && (IsPresent(version) || IsPresent(capabilities) || IsPresent(Property(meta, McpProtocol.ClientInfoKey))));
        if (!modern) return new McpRequestContext(method, @params, version: null, capabilities: default);

        if (AsString(Property(request, "jsonrpc")) != "2.0")
            throw new McpException(McpErrorCode.InvalidRequest, "\"jsonrpc\" has to be \"2.0\"");

        // Before the other checks: a revision this server doesn't know may have different rules.
        var requested = AsString(version)
            ?? throw new McpException(McpErrorCode.InvalidParams, $"_meta has no \"{McpProtocol.VersionKey}\" string");
        if (!McpProtocol.ModernVersions.Contains(requested))
            throw new McpException(McpErrorCode.UnsupportedProtocolVersion, "Unsupported protocol version",
                new { supported = McpProtocol.ModernVersions, requested });

        if (capabilities.ValueKind != JsonValueKind.Object)
            throw new McpException(McpErrorCode.InvalidParams, $"_meta has no \"{McpProtocol.ClientCapabilitiesKey}\" object");

        return new McpRequestContext(method, @params, requested, capabilities);
    }

    /// <summary>The property, or an undefined element if there's none or <paramref name="element"/> isn't an object.</summary>
    internal static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    /// <summary>The element's string, or null if it isn't one or has an escape that isn't valid text (a lone <c>\ud800</c>).</summary>
    internal static string? AsString(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String) return null;
        try { return element.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static bool IsPresent(JsonElement element) => element.ValueKind != JsonValueKind.Undefined;
}
