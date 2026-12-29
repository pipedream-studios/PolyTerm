using System.Text.Json;

namespace PolyTerm.Mcp;

/// <summary>
/// Minimal MCP JSON-RPC 2.0 server over stdio.
/// Serves modern clients (2026-07-28: each request says its own version, and <c>server/discover</c>) and legacy
/// ones (an <c>initialize</c> handshake) side by side, choosing for each request. See <see cref="McpProtocol"/>.
/// Tool calls are proxied to PolyTerm.App via <see cref="PolyTermClient"/>.
/// </summary>
internal sealed class McpServer
{
    /// <summary>
    /// For lists that only change when polyterm-mcp itself is replaced. A client may keep them across restarts, so
    /// this is also how long one could go on using an old list after an update.
    /// </summary>
    private static readonly McpCacheHint FixedList = new(TimeSpan.FromHours(1), Public: true);

    private static readonly HashSet<string> ToolNames =
        [.. ((Dictionary<string, object>[])ToolsList()["tools"]!).Select(tool => (string)tool["name"])];

    private readonly IPolyTermClient _client;
    private readonly Dictionary<string, McpMethod> _modernMethods;
    private readonly Dictionary<string, McpMethod> _legacyMethods;

    private readonly object _inFlightLock = new();
    private readonly Dictionary<object, CancelSlot> _inFlight = [];

    // Set once a client has sent initialize, which makes this process's client a legacy one.
    private volatile bool _initialized;

    /// <param name="client">Runs the tool calls.</param>
    /// <param name="extraFeatures">For tests: features to offer besides PolyTerm's own.</param>
    public McpServer(IPolyTermClient client, params McpFeature[] extraFeatures)
    {
        _client = client;

        // Everything the server offers. Add a protocol extension here.
        McpFeature[] features =
        [
            new()
            {
                Capabilities     = { ["tools"] = new { } },
                Methods          =
                {
                    ["tools/list"] = new((_, _) => Task.FromResult(ToolsList()), FixedList),
                    ["tools/call"] = new(ToolsCallAsync),
                },
                ForLegacyClients = true,
            },
            SkillsFeature.Create(SkillCatalog.Embedded),
            McpTasks.Feature(client),
            .. extraFeatures,
        ];
        var legacyFeatures = features.Where(f => f.ForLegacyClients).ToArray();

        var discovered = Discover(features);
        _modernMethods = MethodsOf(features);
        _modernMethods.Add("server/discover", new((_, _) => Task.FromResult(new Dictionary<string, object?>(discovered)), FixedList));

        var legacyCapabilities = Merge(legacyFeatures.Select(f => f.Capabilities));
        _legacyMethods = MethodsOf(legacyFeatures);
        _legacyMethods.Add("initialize", new((request, _) => Task.FromResult(Initialize(request, legacyCapabilities))));
        _legacyMethods.Add("ping", new((_, _) => Task.FromResult(new Dictionary<string, object?>())));
    }

    /// <summary>
    /// Reads newline-delimited JSON-RPC requests from <paramref name="stdin"/> and writes responses
    /// to <paramref name="stdout"/> until the stream ends or <paramref name="ct"/> is cancelled.
    /// Malformed requests get a JSON-RPC error response rather than tearing down the loop;
    /// notifications (messages with no <c>id</c>) produce no response, and <c>notifications/cancelled</c>
    /// cancels the matching in-flight request (issue #423).
    /// <para/>
    /// It keeps reading while tool calls run, so a slow one doesn't hold up the rest (issue #414). Responses go
    /// out as calls finish, not necessarily in request order; JSON-RPC matches them by <c>id</c>. When the input
    /// ends, it waits for the calls still running.
    /// </summary>
    public async Task RunAsync(TextReader stdin, TextWriter stdout, CancellationToken ct)
    {
        // Responses come from several tasks, and one line has to be written whole before the next starts.
        using var writeLock = new SemaphoreSlim(1, 1);
        var running = new List<Task>();

        while (!ct.IsCancellationRequested)
        {
            string? line;
            try { line = await stdin.ReadLineAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;

            // Started on this thread, not with Task.Run: a tool call gets as far as taking its place in the send
            // order before the next line is read, so calls reach PolyTerm in the order the client made them.
            running.RemoveAll(t => t.IsCompletedSuccessfully);
            running.Add(RespondAsync(line, stdout, writeLock, ct));
        }

        await Task.WhenAll(running).ConfigureAwait(false);
    }

    private async Task RespondAsync(string line, TextWriter stdout, SemaphoreSlim writeLock, CancellationToken ct)
    {
        string? response;
        try   { response = await HandleMessageAsync(line, ct).ConfigureAwait(false); }
        catch (Exception ex) { response = ErrorWithoutId(McpErrorCode.InvalidRequest, ex.Message); }

        if (response is null) return; // nothing to answer

        try
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await stdout.WriteLineAsync(response.AsMemory(), ct).ConfigureAwait(false);
                await stdout.FlushAsync(ct).ConfigureAwait(false);
            }
            finally { writeLock.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* shutting down */ }
    }

    private async Task<string?> HandleMessageAsync(string line, CancellationToken ct)
    {
        JsonDocument parsed;
        try { parsed = JsonDocument.Parse(line); }
        catch (JsonException ex) { return ErrorWithoutId(McpErrorCode.ParseError, $"Parse error: {ex.Message}"); }

        using var doc = parsed;
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return ErrorWithoutId(McpErrorCode.InvalidRequest, "A message has to be a JSON object");

        // Notifications (no id) — act on notifications/cancelled, never respond.
        if (!root.TryGetProperty("id", out var idProp))
        {
            HandleNotification(root);
            return null;
        }

        var id = TryReadId(idProp);
        if (id is null && idProp.ValueKind != JsonValueKind.Null)
            return ErrorWithoutId(McpErrorCode.InvalidRequest, "\"id\" has to be a string or an integer");

        if (McpRequestContext.AsString(McpRequestContext.Property(root, "method")) is not { } method)
            return Error(id, new McpException(McpErrorCode.InvalidRequest, "\"method\" has to be a string"));

        McpRequestContext request;
        try { request = McpRequestContext.Read(method, root); }
        catch (McpException ex) { return id is null ? ErrorWithoutId(ex.Code, ex.Message) : Error(id, ex); }

        // Legacy clients can, as they always could, and get an answer with a null id.
        if (id is null && request.IsModern)
            return ErrorWithoutId(McpErrorCode.InvalidRequest, "\"id\" can't be null");

        if (method == "initialize") _initialized = true;

        // A legacy client mustn't cancel initialize.
        using var cancelSlot = id is not null && method != "initialize" ? RegisterInFlight(id) : null;
        try
        {
            using var linked = cancelSlot is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, cancelSlot.Token)
                : null;
            var requestCt = linked?.Token ?? ct;

            var result = await DispatchAsync(request, requestCt).ConfigureAwait(false);
            if (cancelSlot is { IsCancelled: true }) return null; // MCP: no response for a cancelled request
            return Serialize(new { jsonrpc = "2.0", id, result });
        }
        catch (OperationCanceledException) when (cancelSlot is { IsCancelled: true } || ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (cancelSlot is { IsCancelled: true }) return null;
            return Error(id, ex as McpException ?? new McpException(
                request.IsModern ? McpErrorCode.InternalError : McpErrorCode.LegacyToolFailure, ex.Message));
        }
        finally
        {
            if (cancelSlot is not null && id is not null)
                UnregisterInFlight(id, cancelSlot);
        }
    }

    private void HandleNotification(JsonElement root)
    {
        if (McpRequestContext.AsString(McpRequestContext.Property(root, "method")) != "notifications/cancelled")
            return;

        var requestId = TryReadId(McpRequestContext.Property(McpRequestContext.Property(root, "params"), "requestId"));
        if (requestId is null) return;

        CancelSlot? target;
        lock (_inFlightLock)
        {
            _inFlight.TryGetValue(requestId, out target);
        }
        target?.Cancel();
    }

    private CancelSlot RegisterInFlight(object id)
    {
        var slot = new CancelSlot();
        lock (_inFlightLock)
        {
            _inFlight[id] = slot;
        }
        return slot;
    }

    private void UnregisterInFlight(object id, CancelSlot slot)
    {
        lock (_inFlightLock)
        {
            if (_inFlight.TryGetValue(id, out var current) && ReferenceEquals(current, slot))
                _inFlight.Remove(id);
        }
    }

    private async Task<Dictionary<string, object?>> DispatchAsync(McpRequestContext request, CancellationToken ct)
    {
        if (!(request.IsModern ? _modernMethods : _legacyMethods).TryGetValue(request.Method, out var method))
            throw new McpException(McpErrorCode.MethodNotFound, $"Method not found: {request.Method}");

        var result = await method.Handle(request, ct).ConfigureAwait(false);
        if (request.IsModern) AddModernFields(result, method.Cache);
        return result;
    }

    /// <summary>Adds what every modern result has to carry, keeping whatever the handler set itself.</summary>
    private static void AddModernFields(Dictionary<string, object?> result, McpCacheHint? cache)
    {
        result.TryAdd("resultType", McpProtocol.CompleteResult);

        // Only a finished result can be cached.
        if (cache is not null && result["resultType"] is McpProtocol.CompleteResult)
        {
            result.TryAdd("ttlMs", (long)cache.TimeToLive.TotalMilliseconds);
            result.TryAdd("cacheScope", cache.Public ? "public" : "private");
        }

        result.TryAdd("_meta", new Dictionary<string, object?>());
        ((Dictionary<string, object?>)result["_meta"]!).TryAdd(McpProtocol.ServerInfoKey, McpProtocol.ServerInfo);
    }

    // ── MCP protocol responses ────────────────────────────────────────────────

    private static Dictionary<string, McpMethod> MethodsOf(IEnumerable<McpFeature> features) => Merge(features.Select(f => f.Methods));

    // Throws if two features claim the same name.
    private static Dictionary<string, T> Merge<T>(IEnumerable<Dictionary<string, T>> parts) =>
        parts.SelectMany(part => part).ToDictionary(entry => entry.Key, entry => entry.Value);

    private static Dictionary<string, object?> Discover(McpFeature[] features)
    {
        var capabilities = Merge(features.Select(f => f.Capabilities));
        var extensions   = Merge(features.Select(f => f.Extensions));
        if (extensions.Count > 0) capabilities["extensions"] = extensions;

        // Only modern versions: a client is meant to use one of these in _meta next, where a legacy one is refused.
        return new() { ["supportedVersions"] = McpProtocol.ModernVersions, ["capabilities"] = capabilities };
    }

    private static Dictionary<string, object?> Initialize(McpRequestContext request, Dictionary<string, object> capabilities)
    {
        var requested = McpRequestContext.AsString(McpRequestContext.Property(request.Params, "protocolVersion"));
        return new()
        {
            ["protocolVersion"] = McpProtocol.LegacyVersions.Contains(requested) ? requested : McpProtocol.FallbackLegacyVersion,
            ["capabilities"]    = capabilities,
            ["serverInfo"]      = McpProtocol.ServerInfo,
        };
    }

    private static Dictionary<string, object?> ToolsList() => new()
    {
        ["tools"] = new[]
        {
            Tool("session_list",
                 "List all open terminal sessions in PolyTerm.",
                 Schema(), readOnly: true),

            Tool("connection_list",
                 "List all saved connections in PolyTerm's vault (not just currently-open sessions). " +
                 "Use this to discover what's available before calling connection_open. Several can have the same " +
                 "name: host and folder tell them apart.",
                 Schema(), readOnly: true),

            Tool("connection_open",
                 "Open a new session from a saved connection, by name or by exact profile_id " +
                 "(at least one required; profile_id wins if both are given). Name matching is " +
                 "case-insensitive: an exact match wins over a substring one. If several connections match, " +
                 "nothing is opened and the error lists them. May require human approval depending on the " +
                 "connection's MCP policy — if denied, the error explains why. On success, the new " +
                 "session's ID is usable with terminal_*/sftp_* tools just like any session from " +
                 "session_list, and it appears as a real tab in the running app. If your client supports tasks, " +
                 "one that takes more than a few seconds becomes one, whose status says whether it's connecting " +
                 "or the user has to answer something in PolyTerm.",
                 Schema(
                     Prop("name",       "string", "Connection name to search for (fuzzy)"),
                     Prop("profile_id", "string", "Exact saved-connection ID (takes precedence over name)")),
                 required: []),

            Tool("connection_create",
                 "Suggest a new saved connection. Opens PolyTerm's New Connection dialog with these values filled in; " +
                 "the user checks them, chooses the login and saves, or closes it. Nothing is saved until then. " +
                 "Returns the profile_id for connection_open, and the details as the user saved them, which may " +
                 "differ. It doesn't connect, and never takes a password or other login: the user sets that in the " +
                 "dialog. Can't change an existing connection. If your client supports tasks, it becomes one while the user decides.",
                 Schema(
                     Prop("protocol", "string", "ssh, rdp, vnc, telnet, rlogin, raw, serial, http or https"),
                     Prop("name",     "string", "Name to show in the connection list"),
                     Prop("host",     "string", "Host name or IP address. For serial, the port's name, e.g. COM3 or /dev/ttyUSB0"),
                     Prop("port",     "integer", "Port number (default: the protocol's own)"),
                     Prop("username", "string", "User to log in as, for ssh, rdp, telnet, rlogin and raw"),
                     Prop("folder",   "string", "Existing folder to put it in, as connection_list gives it, e.g. \"Production / Web\""),
                     Prop("private_key_path", "string", "SSH only: path of a private key file on the user's computer. The path, never the key itself")),
                 required: ["protocol", "name", "host"]),

            Tool("connection_close",
                 "Close an open session by ID.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list or connection_open")),
                 required: ["session_id"]),

            Tool("terminal_read",
                 "Read the last N lines from a session's terminal output buffer. The current unfinished line " +
                 "(typically a prompt with no newline, e.g. 'Password: ' or '--More--') counts as the last line.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list"),
                     Prop("lines",      "integer","Lines to return (default 50)")),
                 required: ["session_id"], readOnly: true),

            Tool("terminal_execute",
                 "Send a command to a terminal session, wait for it to finish, and return its output, " +
                 "followed by a line with its exit code: [exit code 0]. Completion and the exit code come " +
                 "from a marker appended to the command, after a one-off probe identifies the session's " +
                 "shell (bash/zsh/sh, fish, PowerShell or cmd). Other shells and CLIs fall back to " +
                 "waiting for output to settle: there is no exit code line, and the output ends with the " +
                 "prompt left after the command. If timeout_seconds passes first, a [timed out - ...] line " +
                 "follows the output, which ends with the current unfinished line, and the command is still " +
                 "running or waiting for input. If your client supports tasks, a command that takes more than " +
                 "a few seconds becomes one, and you get its result when it ends; one waiting for input stays " +
                 "'working'. Either way, follow the command with terminal_read and answer a prompt with " +
                 "terminal_send_keys. Never send a password that way: ask the user to type it in " +
                 "PolyTerm instead. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id",      "string",  "Session ID from session_list"),
                     Prop("command",         "string",  "Shell command to run"),
                     Prop("timeout_seconds", "integer", "Max wait time in seconds (default 30, or 3600 if your client supports tasks)"),
                     Prop("shell",           "string",  "auto (default), posix, fish, powershell, cmd, or none to skip the marker and just wait for output to settle")),
                 required: ["session_id", "command"]),

            Tool("terminal_send_keys",
                 "Send raw key input to a terminal session. " +
                 "Use \\u0003 for Ctrl+C, \\u0004 for Ctrl+D, etc. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list"),
                     Prop("keys",       "string", "String sent verbatim to the terminal")),
                 required: ["session_id", "keys"]),

            Tool("sftp_list",
                 "List files and directories at a remote path via SFTP.",
                 Schema(
                     Prop("session_id", "string", "Session ID — must have has_sftp=true"),
                     Prop("path",       "string", "Remote directory path (default /)")),
                 required: ["session_id"], readOnly: true),

            Tool("sftp_read",
                 "Download and return the text content of a remote file (max 200 KB). " +
                 "Only works for UTF-8 text files.",
                 Schema(
                     Prop("session_id", "string", "Session ID — must have has_sftp=true"),
                     Prop("path",       "string", "Absolute remote file path")),
                 required: ["session_id", "path"], readOnly: true),

            Tool("sftp_write",
                 "Write (create or overwrite) a remote file with the given text content. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID — must have has_sftp=true"),
                     Prop("path",       "string", "Absolute remote file path"),
                     Prop("content",    "string", "UTF-8 text to write")),
                 required: ["session_id", "path", "content"]),

            Tool("sftp_delete",
                 "Delete a remote file or empty directory. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID — must have has_sftp=true"),
                     Prop("path",       "string", "Absolute remote path to delete")),
                 required: ["session_id", "path"]),

            Tool("sftp_rename",
                 "Rename or move a remote file or directory. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id",   "string", "Session ID — must have has_sftp=true"),
                     Prop("source",       "string", "Current absolute remote path"),
                     Prop("destination",  "string", "New absolute remote path")),
                 required: ["session_id", "source", "destination"]),

            Tool("framebuffer_screenshot",
                 "Capture a screenshot of an RDP or VNC session's desktop as a PNG image.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be RDP or VNC")),
                 required: ["session_id"], readOnly: true),

            Tool("framebuffer_click",
                 "Click at a coordinate on an RDP or VNC session's desktop (coordinates are in the " +
                 "session's own screen space, from framebuffer_screenshot). " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be RDP or VNC"),
                     Prop("x",          "integer","X coordinate"),
                     Prop("y",          "integer","Y coordinate"),
                     Prop("button",     "string", "left, right, or middle (default left)")),
                 required: ["session_id", "x", "y"]),

            Tool("framebuffer_type",
                 "Type literal text into an RDP or VNC session's desktop (types into whatever " +
                 "currently has focus there — click a field first if needed). " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be RDP or VNC"),
                     Prop("text",       "string", "Text to type")),
                 required: ["session_id", "text"]),

            Tool("framebuffer_key",
                 "Press a single named key on an RDP or VNC session's desktop — e.g. Return, Tab, " +
                 "Escape, BackSpace, Delete, Up/Down/Left/Right, Home, End, Prior/Next (page up/down), " +
                 "F1-F12. Use framebuffer_type for literal text instead. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be RDP or VNC"),
                     Prop("key",        "string", "Named key, e.g. \"Return\", \"Escape\", \"F5\"")),
                 required: ["session_id", "key"]),

            Tool("framebuffer_resize",
                 "Request a remote desktop resolution resize on a single-screen VNC session whose " +
                 "server supports ExtendedDesktopSize (best-effort — even once sent, a server may " +
                 "refuse or ignore it). Not supported for RDP sessions. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be a VNC session supporting ExtendedDesktopSize (RDP is not supported)"),
                     Prop("width",      "integer","New width in pixels"),
                     Prop("height",     "integer","New height in pixels")),
                 required: ["session_id", "width", "height"]),

            Tool("webview_get_url",
                 "Get the current address of an HTTP or HTTPS session's web page.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be HTTP or HTTPS, shown in a PolyTerm tab")),
                 required: ["session_id"], readOnly: true),

            Tool("webview_navigate",
                 "Open an address in an HTTP or HTTPS session's web page. Returns without waiting for the " +
                 "page to load: until it has, webview_invoke_script may still run in the previous page, so " +
                 "check location.href and document.readyState first. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be HTTP or HTTPS, shown in a PolyTerm tab"),
                     Prop("url",        "string", "Full http:// or https:// address")),
                 required: ["session_id", "url"]),

            Tool("webview_invoke_script",
                 "Run JavaScript in an HTTP or HTTPS session's web page, with that page's own access " +
                 "(including to a site the user is logged in to). Returns JSON whose \"result\" is the script's " +
                 "value as JSON, the same on every platform: a string, number, boolean, array, object or null. " +
                 "undefined and functions give null, and a DOM element gives {}, so return its text or " +
                 "attributes instead. A script that throws or has a syntax error is returned as an error. " +
                 "Promises aren't waited for. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id", "string", "Session ID from session_list — must be HTTP or HTTPS, shown in a PolyTerm tab"),
                     Prop("script",     "string", "An expression, e.g. document.title, or statements that use return to give a value, e.g. const n = document.links.length; return n")),
                 required: ["session_id", "script"]),
        },
    };

    // ── Tool call dispatch ────────────────────────────────────────────────────

    private async Task<Dictionary<string, object?>> ToolsCallAsync(McpRequestContext request, CancellationToken ct)
    {
        var name = McpRequestContext.AsString(McpRequestContext.Property(request.Params, "name"))
            ?? throw new McpException(McpErrorCode.InvalidParams, "tools/call needs the tool's \"name\"");
        if (!ToolNames.Contains(name))
            throw new McpException(McpErrorCode.InvalidParams, $"Unknown tool: {name}");

        var argsEl = McpRequestContext.Property(request.Params, "arguments");
        if (request.IsModern && argsEl.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            throw new McpException(McpErrorCode.InvalidParams, "\"arguments\" has to be an object");
        var args = argsEl.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argsEl)
            : null;

        JsonElement result;
        try
        {
            // Only if this very request says so: a client that doesn't expect a task fails the call.
            result = await (name is "terminal_execute" or "connection_open" or "connection_create" && request.SupportsExtension(McpTasks.Extension)
                ? _client.CallAllowingTaskAsync(name, args, ct)
                : _client.CallAsync(name, args, ct)).ConfigureAwait(false);
        }
        catch (Exception ex) when (request.IsModern && !ct.IsCancellationRequested)
        {
            // The specification wants a failed tool reported as a result, which clients should show the agent. They
            // only may show it a JSON-RPC error, and it has to learn why it was denied. Legacy clients keep the error.
            return ToolFailure(ex.Message);
        }

        return McpTasks.Created(result) ?? ToolResult(result);
    }

    internal static Dictionary<string, object?> ToolFailure(string message)
    {
        var failure = TextContent(message);
        failure["isError"] = true;
        return failure;
    }

    /// <summary>What a client gets for PolyTerm's answer to a tool call, whether it came directly or through a task.</summary>
    internal static Dictionary<string, object?> ToolResult(JsonElement result)
    {
        // framebuffer_screenshot returns an actual image content block (so the agent can see the
        // screenshot, not just a text description of it) rather than the generic text/raw-JSON
        // fallback every other tool uses.
        if (result.TryGetProperty("image_base64", out var img))
        {
            return new()
            {
                ["content"] = new object[]
                {
                    new { type = "image", data = img.GetString() ?? "", mimeType = "image/png" },
                },
            };
        }

        // Extract the human-readable text; fall back to raw JSON for structured results (which already
        // carry every field, "approval" included)
        if (!result.TryGetProperty("text", out var t))
            return TextContent(result.GetRawText());

        var text = t.GetString() ?? "";
        foreach (var line in new[] { CommandStatus(result), ApprovalStatus(result) })
            if (line is not null)
                text = text.Length == 0 ? line : $"{text}\n{line}";

        return TextContent(text);
    }

    private static Dictionary<string, object?> TextContent(string text) =>
        new() { ["content"] = new[] { new { type = "text", text } } };

    /// <summary>
    /// A gated tool's "approval" field (#228) as a closing line of the text block, since only "text" reaches the
    /// agent for results that have one (terminal_execute): "[approval: policy=Prompt, decided_by=user]". Null when
    /// the result has no approval field.
    /// </summary>
    private static string? ApprovalStatus(JsonElement result)
    {
        if (!result.TryGetProperty("approval", out var a) || a.ValueKind != JsonValueKind.Object)
            return null;
        var policy    = a.TryGetProperty("policy", out var p) ? p.GetString() : null;
        var decidedBy = a.TryGetProperty("decided_by", out var d) ? d.GetString() : null;
        return $"[approval: policy={policy}, decided_by={decidedBy}]";
    }

    /// <summary>
    /// terminal_execute's exit_code/timed_out as a closing line of the text block, since only "text" reaches the
    /// agent: "[exit code 0]", or a note that it timed out or why PolyTerm stopped following it. Null for other tools, and when neither is known (an
    /// unrecognised shell, where completion was judged by output settling).
    /// </summary>
    private static string? CommandStatus(JsonElement result)
    {
        if (McpRequestContext.AsString(McpRequestContext.Property(result, "interrupted")) is { } interrupted)
            return interrupted switch
            {
                "session_closed"  => "[the session closed before the command was seen to finish]",
                "connection_lost" => "[the connection dropped before the command was seen to finish - its shell is gone]",
                "ctrl_c"          => "[Ctrl+C was sent to the terminal, so PolyTerm stopped waiting - see terminal_read for whether the command stopped]",
                _                 => $"[PolyTerm stopped waiting for the command: {interrupted}]",
            };
        if (result.TryGetProperty("timed_out", out var to) && to.ValueKind == JsonValueKind.True)
            return "[timed out - the command may still be running or waiting for input; see terminal_read / terminal_send_keys]";
        if (result.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number)
            return $"[exit code {code.GetInt32()}]";
        return null;
    }

    // ── Schema helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Builds a tool definition, emitting the schema's <c>required</c> list. A tool that takes
    /// "session_id" also advertises "id" as an alias (some MCP proxy layers strip a literal
    /// "session_id" argument), so neither is listed as strictly required — the bridge accepts either
    /// and errors clearly if both are missing. <paramref name="readOnly"/> adds the <c>readOnlyHint</c>
    /// annotation, which matters beyond description: Claude Code only sends calls from one message together if
    /// their tools are marked with it (tested with 2.1.332, issue #414). Only for a tool that changes nothing.
    /// </summary>
    private static Dictionary<string, object> Tool(string name, string description, Dictionary<string, object> inputSchema,
        string[]? required = null, bool readOnly = false)
    {
        var props = (Dictionary<string, object>)inputSchema["properties"];
        if (props.ContainsKey("session_id") && !props.ContainsKey("id"))
            props["id"] = new { type = "string", description = "Alias for session_id — use if session_id is not passed through" };

        var req = (required ?? []).Where(r => r != "session_id").ToArray();
        if (req.Length > 0) inputSchema["required"] = req;

        var tool = new Dictionary<string, object>
        {
            ["name"] = name, ["description"] = description, ["inputSchema"] = inputSchema,
        };
        if (readOnly) tool["annotations"] = new { readOnlyHint = true };
        return tool;
    }

    private static Dictionary<string, object> Schema(params object[] props)
    {
        if (props.Length == 0)
            return new() { ["type"] = "object", ["properties"] = new Dictionary<string, object>() };

        // props are (name, type, desc) triples built by Prop()
        var dict = new Dictionary<string, object>();
        foreach (var p in props)
        {
            var tuple = (ValueTuple<string, object>)p;
            dict[tuple.Item1] = tuple.Item2;
        }
        return new() { ["type"] = "object", ["properties"] = dict };
    }

    private static (string, object) Prop(string name, string type, string description) =>
        (name, new { type, description });

    // ── Utilities ─────────────────────────────────────────────────────────────

    private static string Serialize(object o) => JsonSerializer.Serialize(o);

    private static object? TryReadId(JsonElement idProp) => idProp.ValueKind switch
    {
        JsonValueKind.Number when idProp.TryGetInt32(out var i) => i,
        JsonValueKind.Number when idProp.TryGetInt64(out var l) => l,
        JsonValueKind.String => McpRequestContext.AsString(idProp),
        _ => null,
    };

    private static string Error(object? id, McpException ex) =>
        Serialize(new { jsonrpc = "2.0", id, error = ErrorBody(ex) });

    /// <summary>
    /// Answers a message whose id can't be read. Null, so no answer, once the client has turned out to be a legacy
    /// one: those revisions have no error without an id, and this server has always kept quiet.
    /// </summary>
    private string? ErrorWithoutId(int code, string message) =>
        _initialized ? null : Serialize(new { jsonrpc = "2.0", error = ErrorBody(new McpException(code, message)) });

    private static object ErrorBody(McpException ex) => ex.ErrorData is null
        ? new { code = ex.Code, message = ex.Message }
        : new { code = ex.Code, message = ex.Message, data = ex.ErrorData };

    /// <summary>
    /// Coordinates cancelling one in-flight request with disposing its <see cref="CancellationTokenSource"/> when
    /// the request finishes, so concurrent cancellation and completion never throw <see cref="ObjectDisposedException"/>.
    /// </summary>
    private sealed class CancelSlot : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private int _state; // 0 = open, 1 = cancelling, 2 = cancelled, 3 = disposed
        private volatile bool _cancelled;

        public CancellationToken Token => _cts.Token;
        public bool IsCancelled => _cancelled;

        public void Cancel()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) != 0) return;
            _cancelled = true;
            try { _cts.Cancel(); }
            finally
            {
                if (Interlocked.CompareExchange(ref _state, 2, 1) != 1)
                    _cts.Dispose();
            }
        }

        public void Dispose()
        {
            var prev = Interlocked.Exchange(ref _state, 3);
            if (prev is 0 or 2)
                _cts.Dispose();
        }
    }
}
