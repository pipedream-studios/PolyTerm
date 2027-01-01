using System.Text.Json;
using Microsoft.Extensions.Logging;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary><c>session_list</c> and the <c>connection_*</c> tools: the saved connections, and opening and closing sessions.</summary>
internal sealed class McpConnectionTools(
    ISessionManager sessions,
    IProfileStore profiles,
    IProtocolRegistry? protocols,
    McpSessionTracker tracker,
    McpApprovalCheck approvals,
    McpAuditLogger audit,
    McpConnectionReporter? reporter,
    LinuxFreeRdpVersionCheck? freeRdpVersionCheck,
    ConnectPromptQueue? connectPrompts,
    ILogger logger)
{
    /// <summary>How long a session nobody wants any more has to close before its call ends regardless.</summary>
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(5);

    public object SessionList()
    {
        return new
        {
            sessions = tracker.GetSessions().Select(s => new
            {
                id       = s.SessionId.ToString(),
                name     = s.Profile.Name,
                protocol = s.Profile.ProtocolId,
                state    = s.State.ToString(),
                has_sftp = s.FileTransfer is not null,
            }).ToArray(),
        };
    }

    /// <summary>
    /// Lists all saved non-folder connections with folder inheritance resolved so inherited
    /// <c>host</c> values appear instead of <c>null</c> (issue #591), and with the folder they're in, because
    /// names needn't be unique (issue #836).
    /// </summary>
    public async Task<object> ConnectionListAsync(CancellationToken ct)
    {
        var all  = await profiles.GetAllAsync(ct).ConfigureAwait(false);
        var byId = all.ToDictionary(p => p.Id);
        return new
        {
            connections = all.Where(p => !p.IsFolder).Select(p =>
            {
                var resolved = ProfileInheritance.Resolve(p, byId);
                return new
                {
                    id       = resolved.Id.ToString(),
                    name     = resolved.Name,
                    protocol = resolved.ProtocolId,
                    host     = resolved.Host,
                    folder   = FolderPath(p, byId),
                };
            }).ToArray(),
        };
    }

    /// <summary>The folders a connection is in, outermost first ("Production / Web"), or null if it isn't in one.</summary>
    private static string? FolderPath(ConnectionProfile profile, IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var folders = ProfileInheritance.GetAncestors(profile.ParentId, byId, profile.Id);
        return folders.Count == 0 ? null : string.Join(" / ", folders.Reverse().Select(f => f.Name));
    }

    /// <summary>Host and port as shown to people, or null for a connection without a host, such as a local shell.</summary>
    private static string? Address(ConnectionProfile resolved) =>
        string.IsNullOrWhiteSpace(resolved.Host) ? null
        : resolved.Port is { } port ? $"{resolved.Host}, port {port}"
        : resolved.Host;

    /// <summary>
    /// Resolves the target profile by exact <c>profile_id</c> if given, else by <c>name</c>
    /// (case-insensitive: exact matches win over substring ones, and either is only accepted if
    /// it's the only one), gate-checks opening it, and opens it via
    /// <see cref="ISessionManager.OpenAsync"/>. Newly opened sessions are picked up automatically by
    /// <see cref="McpSessionTracker"/> — the same way as GUI-opened ones — so no separate
    /// tracking step is needed here, and the session shows up as a real tab in the running app too.
    /// A failed connect gets no tab, so it's reported to the window through <see cref="McpConnectionReporter"/>
    /// as well as being returned to the client. If the call is cancelled as it connects, the session is closed again,
    /// because the client doesn't know of it. For a call that may be a task (<paramref name="task"/>, issue #826) that
    /// holds until the client has asked for the result.
    /// </summary>
    public async Task<object> ConnectionOpenAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        var profile = await ResolveProfileForOpenAsync(@params, ct).ConfigureAwait(false);

        task?.Report("Waiting for approval in PolyTerm.");
        var detail   = await DescribeOpenAsync(profile, ct).ConfigureAwait(false);
        var approval = await approvals.CheckAsync(McpAction.ConnectionOpen, profile, detail, ct).ConfigureAwait(false);

        var session = await OpenAndReportAsync(profile, task, ct).ConfigureAwait(false);

        McpAuditCall.Current?.Opened(session.SessionId.ToString(), session.Profile.Name);

        const string closedAgain = "Cancelled just as it connected, so the session was closed again.";
        if (ct.IsCancellationRequested
            || task?.TryCommitUntilCollected(closedAgain, () => _ = CloseUnwantedAsync(session)) == false)
        {
            await CloseUnwantedAsync(session).ConfigureAwait(false);
            throw new CallCancelledException(closedAgain);
        }

        return new
        {
            session_id = session.SessionId.ToString(),
            name       = session.Profile.Name,
            protocol   = session.Profile.ProtocolId,
            state      = session.State.ToString(),
            approval   = approval.ToResponse(),
        };
    }

    /// <summary>
    /// Shows the user the New Connection dialog filled in with the agent's suggestion (issue #196), and returns what they
    /// saved, which may differ from it. Opening it is a separate call, with its own approval.
    /// </summary>
    public async Task<object> ConnectionCreateAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        if (protocols is null) throw new InvalidOperationException("connection_create isn't available.");
        var draft = NewConnectionDraft.Read(@params, await profiles.GetAllAsync(ct).ConfigureAwait(false), protocols);

        task?.Report("Waiting for the user to check and save the connection in PolyTerm.");
        var (decision, saved) = await approvals.AskForConnectionAsync(draft, ct).ConfigureAwait(false);
        if (saved is null)
            throw new UnauthorizedAccessException(decision.Prompted
                ? "The user closed the New Connection dialog without saving. No connection was created."
                : $"Denied by MCP approval policy: {decision.DenialReason}. No connection was created.");

        var byId = (await profiles.GetAllAsync(CancellationToken.None).ConfigureAwait(false)).ToDictionary(p => p.Id);
        var resolved = ProfileInheritance.Resolve(saved, byId);
        return new
        {
            profile_id = saved.Id.ToString(),
            name       = saved.Name,
            protocol   = saved.ProtocolId,
            host       = resolved.Host,
            port       = resolved.Port,
            username   = ProfileInheritance.TryGetNonEmptyUsername(saved.Settings, out var username) ? username : null,
            folder     = FolderPath(saved, byId),
            approval   = decision.ToResponse(),
        };
    }

    /// <summary>Opens a session for <paramref name="profile"/>, showing it in the window as in progress, and as an error if it fails.</summary>
    private async Task<IProtocolSession> OpenAndReportAsync(ConnectionProfile profile, McpTask? task, CancellationToken ct)
    {
        const string connectingMessage = "Connecting.";
        freeRdpVersionCheck?.LogIfOldForMcp(profile.ProtocolId, profile.Name);
        using var connecting = reporter?.Connecting(profile.Name);
        if (task is not null)
        {
            task.Report(connectingMessage);
            // The only question a connect from MCP asks. A login or an unlocked vault it does without, and fails.
            connectPrompts?.Watch(asking => task.Report(asking
                ? "Waiting for the user: PolyTerm is asking them whether to trust the server's changed host key or certificate."
                : connectingMessage));
        }

        try
        {
            return await sessions.OpenAsync(profile.Id, ct).ConfigureAwait(false);
        }
        // Not a failure to show when the bridge is stopping or the call was cancelled. A timeout inside the
        // connect also surfaces as a cancellation, with our token not cancelled, and that one is reported.
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            reporter?.Failed(profile.Name, ex.Message);
            throw;
        }
    }

    /// <summary>Closes a session that opened for a call its client has cancelled. Never throws.</summary>
    private async Task CloseUnwantedAsync(IProtocolSession session)
    {
        string? error = null;
        try
        {
            await sessions.CloseAsync(session.SessionId, CancellationToken.None).WaitAsync(CloseTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            logger.LogWarning(ex, "MCP bridge: couldn't close the session of a cancelled connection_open");
        }
        audit.Record("connection_close", session.SessionId.ToString(), session.Profile.Name, "{to cancel connection_open}", success: error is null, error);
    }

    /// <summary>
    /// What the approval prompt says is about to happen. The prompt gives the connection's name, and this says
    /// where it goes, because another connection can have the same name (issue #836).
    /// </summary>
    private async Task<string> DescribeOpenAsync(ConnectionProfile profile, CancellationToken ct)
    {
        var detail = $"open a new {profile.ProtocolId} session";
        if (Address(profile) is { } address)
            detail += $" to {address}";
        if (profile.ParentId is not null)
        {
            var byId = (await profiles.GetAllAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.Id);
            if (FolderPath(profile, byId) is { } folder)
                detail += $"\nFolder: {folder}";
        }
        return detail;
    }

    /// <summary>Internal (not private) so <c>PolyTerm.App.Tests</c> can exercise the name-resolution logic directly.</summary>
    internal async Task<ConnectionProfile> ResolveProfileForOpenAsync(JsonElement @params, CancellationToken ct)
    {
        if (@params.TryGetProperty("profile_id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            && Guid.TryParse(idEl.GetString(), out var id))
        {
            return await profiles.ResolveAsync(id, ct).ConfigureAwait(false);
        }

        var name = @params.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("connection_open requires either 'name' or 'profile_id'.");

        var all = await profiles.GetAllAsync(ct).ConfigureAwait(false);
        var candidates = all.Where(p => !p.IsFolder).ToList();

        // Names needn't be unique, so there can be several exact matches too (issue #836).
        var matches = candidates.Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = candidates.Where(p => p.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1)
            return await profiles.ResolveAsync(matches[0].Id, ct).ConfigureAwait(false);
        if (matches.Count > 1)
        {
            var byId = all.ToDictionary(p => p.Id);
            throw new InvalidOperationException(
                $"'{name}' matches multiple connections: " +
                string.Join("; ", matches.Select(p => Describe(p, byId))) +
                " — use profile_id to disambiguate.");
        }

        throw new InvalidOperationException($"No connection found matching '{name}'. Use connection_list to see what's available.");
    }

    /// <summary>One of several matches, with what tells it from the others: <c>"web" (ssh, 10.0.0.1, folder Production, profile_id ...)</c>.</summary>
    private static string Describe(ConnectionProfile profile, IReadOnlyDictionary<Guid, ConnectionProfile> byId)
    {
        var resolved = ProfileInheritance.Resolve(profile, byId);
        string?[] details =
        [
            resolved.ProtocolId,
            Address(resolved),
            FolderPath(profile, byId) is { } folder ? $"folder {folder}" : null,
            $"profile_id {profile.Id}",
        ];
        return $"\"{profile.Name}\" ({string.Join(", ", details.Where(d => !string.IsNullOrEmpty(d)))})";
    }

    public async Task<object> ConnectionCloseAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        await sessions.CloseAsync(Guid.Parse(sessionId), ct).ConfigureAwait(false);
        return new { ok = true };
    }
}
