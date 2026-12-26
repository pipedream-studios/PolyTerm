using System.Text.Json;

namespace PolyTerm.Mcp;

/// <summary>
/// Minimal MCP JSON-RPC 2.0 server over stdio.
/// Implements the 2024-11-05 protocol version: initialize, tools/list, tools/call, ping.
/// Tool calls are proxied to PolyTerm.App via <see cref="PolyTermClient"/>.
/// </summary>
internal sealed class McpServer(IPolyTermClient client)
{
    private readonly object _inFlightLock = new();
    private readonly Dictionary<object, CancelSlot> _inFlight = [];

    /// <summary>
    /// Reads newline-delimited JSON-RPC requests from <paramref name="stdin"/> and writes responses
    /// to <paramref name="stdout"/> until the stream ends or <paramref name="ct"/> is cancelled.
    /// Malformed requests get a JSON-RPC parse-error response rather than tearing down the loop;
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
        catch (Exception ex) { response = TryBuildParseError(line, ex.Message); }

        if (response is null) return; // notification — no response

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
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;

        // Notifications (no id) — act on notifications/cancelled, never respond.
        if (!root.TryGetProperty("id", out var idProp))
        {
            HandleNotification(root);
            return null;
        }

        var id     = ReadId(idProp);
        var method = root.GetProperty("method").GetString()!;
        root.TryGetProperty("params", out var @params);

        // Per MCP 2024-11-05, initialize must not be cancelled.
        using var cancelSlot = id is not null && method != "initialize" ? RegisterInFlight(id) : null;
        try
        {
            using var linked = cancelSlot is not null
                ? CancellationTokenSource.CreateLinkedTokenSource(ct, cancelSlot.Token)
                : null;
            var requestCt = linked?.Token ?? ct;

            var result = await DispatchAsync(method, @params, requestCt).ConfigureAwait(false);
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
            return Serialize(new { jsonrpc = "2.0", id, error = new { code = -32000, message = ex.Message } });
        }
        finally
        {
            if (cancelSlot is not null && id is not null)
                UnregisterInFlight(id, cancelSlot);
        }
    }

    private void HandleNotification(JsonElement root)
    {
        if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
            return;

        if (methodProp.GetString() != "notifications/cancelled")
            return;

        if (!root.TryGetProperty("params", out var @params) || @params.ValueKind != JsonValueKind.Object)
            return;

        if (!@params.TryGetProperty("requestId", out var reqIdProp))
            return;

        var requestId = TryReadId(reqIdProp);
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

    private async Task<object?> DispatchAsync(string method, JsonElement @params, CancellationToken ct) =>
        method switch
        {
            "initialize"  => Initialize(),
            "ping"        => new { },
            "tools/list"  => ToolsList(),
            "tools/call"  => await ToolsCallAsync(@params, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException($"Method not found: {method}"),
        };

    // ── MCP protocol responses ────────────────────────────────────────────────

    private static object Initialize() => new
    {
        protocolVersion = "2024-11-05",
        capabilities    = new { tools = new { } },
        serverInfo      = new { name = "PolyTerm", version = "1.0.0" },
    };

    private static object ToolsList() => new
    {
        tools = new[]
        {
            Tool("session_list",
                 "List all open terminal sessions in PolyTerm.",
                 Schema(), readOnly: true),

            Tool("connection_list",
                 "List all saved connections in PolyTerm's vault (not just currently-open sessions). " +
                 "Use this to discover what's available before calling connection_open.",
                 Schema(), readOnly: true),

            Tool("connection_open",
                 "Open a new session from a saved connection, by name or by exact profile_id " +
                 "(at least one required; profile_id wins if both are given). Name matching is " +
                 "case-insensitive: an exact match wins outright, otherwise a substring match is only " +
                 "accepted if it's unambiguous. May require human approval depending on the " +
                 "connection's MCP policy — if denied, the error explains why. On success, the new " +
                 "session's ID is usable with terminal_*/sftp_* tools just like any session from " +
                 "session_list, and it appears as a real tab in the running app.",
                 Schema(
                     Prop("name",       "string", "Connection name to search for (fuzzy)"),
                     Prop("profile_id", "string", "Exact saved-connection ID (takes precedence over name)")),
                 required: []),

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
                 "Send a command to a terminal session, wait for it to finish, and return its output " +
                 "(text), exit_code, timed_out and the shell used. Completion and the exit code come " +
                 "from a marker appended to the command, after a one-off probe identifies the session's " +
                 "shell (bash/zsh/sh, fish, PowerShell or cmd). Other shells and CLIs fall back to " +
                 "waiting for output to settle, with exit_code null, and text ends with the prompt left " +
                 "after the command. If timeout_seconds passes first, " +
                 "timed_out is true and text ends with the current unfinished line (e.g. a password " +
                 "prompt) - answer it with terminal_send_keys. " +
                 "May require human approval depending on the session's MCP policy.",
                 Schema(
                     Prop("session_id",      "string",  "Session ID from session_list"),
                     Prop("command",         "string",  "Shell command to run"),
                     Prop("timeout_seconds", "integer", "Max wait time in seconds (default 30)"),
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

    private async Task<object> ToolsCallAsync(JsonElement @params, CancellationToken ct)
    {
        var name    = @params.GetProperty("name").GetString()!;
        var hasArgs = @params.TryGetProperty("arguments", out var argsEl);
        var args    = hasArgs && argsEl.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argsEl)
            : null;

        var result = await client.CallAsync(name, args, ct).ConfigureAwait(false);

        // framebuffer_screenshot returns an actual image content block (so the agent can see the
        // screenshot, not just a text description of it) rather than the generic text/raw-JSON
        // fallback every other tool uses.
        if (result.TryGetProperty("image_base64", out var img))
        {
            return new
            {
                content = new object[]
                {
                    new { type = "image", data = img.GetString() ?? "", mimeType = "image/png" },
                },
            };
        }

        // Extract the human-readable text; fall back to raw JSON for structured results (which already
        // carry every field, "approval" included)
        if (!result.TryGetProperty("text", out var t))
            return new { content = new[] { new { type = "text", text = result.GetRawText() } } };

        var text = t.GetString() ?? "";
        foreach (var line in new[] { CommandStatus(result), ApprovalStatus(result) })
            if (line is not null)
                text = text.Length == 0 ? line : $"{text}\n{line}";

        return new { content = new[] { new { type = "text", text } } };
    }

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
    /// agent: "[exit code 0]", or a timeout note. Null for other tools, and when neither is known (an
    /// unrecognised shell, where completion was judged by output settling).
    /// </summary>
    private static string? CommandStatus(JsonElement result)
    {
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

    private static object? ReadId(JsonElement idProp)
    {
        if (idProp.ValueKind == JsonValueKind.Null) return null;
        return TryReadId(idProp)
            ?? throw new InvalidOperationException($"Unsupported JSON-RPC id kind: {idProp.ValueKind}");
    }

    private static object? TryReadId(JsonElement idProp) => idProp.ValueKind switch
    {
        JsonValueKind.Number when idProp.TryGetInt32(out var i) => i,
        JsonValueKind.Number when idProp.TryGetInt64(out var l) => l,
        JsonValueKind.String => idProp.GetString(),
        _ => null,
    };

    private static string? TryBuildParseError(string line, string message)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("id", out var id)) return null;
            var idVal = ReadId(id);
            return Serialize(new { jsonrpc = "2.0", id = idVal, error = new { code = -32700, message } });
        }
        catch { return null; }
    }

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
