using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Approval;

/// <summary>
/// Asks the <see cref="IApprovalGate"/> on behalf of the MCP tools: under the policy that applies to a session's
/// connection now, and only for as long as the client that made the call is there.
/// </summary>
internal sealed class McpApprovalCheck(IApprovalGate gate, IProfileStore profiles)
{
    // Set for each call to the token for its client disconnecting, so that CheckAsync can cancel an approval
    // prompt if the client leaves, without every tool method having to pass it along.
    private readonly AsyncLocal<CancellationToken> _clientGone = new();

    /// <summary>
    /// Sets the token that closes the prompts of the call being run, in the calling async method and all it goes on to
    /// call. Not async itself, because what an async method sets is undone when it returns.
    /// </summary>
    public void SetClientGone(CancellationToken clientGone) => _clientGone.Value = clientGone;

    /// <summary>
    /// Gate-checks an action on an open session, against the approval policy that applies to it now rather than the
    /// one it had when it opened (issue #369).
    /// </summary>
    public async Task<ApprovalDecision> CheckAsync(McpAction action, SessionEntry entry, string detail, CancellationToken ct)
    {
        var profile = await CurrentProfileForApprovalAsync(entry, ct).ConfigureAwait(false);
        return await CheckAsync(action, profile, detail, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The session's own profile, which dates from when it opened, with the approval policy brought up to date:
    /// <list type="bullet">
    /// <item>a saved connection uses the policy saved now, including none (the app-wide default);</item>
    /// <item>a session that was never saved keeps its own;</item>
    /// <item>a connection deleted since the session opened is denied if the session's own settings resolve to Deny,
    /// and prompts otherwise, so deleting it can't leave an Allow behind.</item>
    /// </list>
    /// Only the policy is replaced, so that the prompt names the connection as the rest of the app shows the session.
    /// If the store can't be read this throws, and the action doesn't run. <c>GetByIdAsync</c> is enough because
    /// folders don't pass <c>mcpPolicy</c> down.
    /// </summary>
    private async Task<ConnectionProfile> CurrentProfileForApprovalAsync(SessionEntry entry, CancellationToken ct)
    {
        var opened = entry.Session.Profile;
        if (!entry.IsSaved) return opened;

        var settings = new Dictionary<string, JsonElement>(opened.Settings);
        if (await profiles.GetByIdAsync(opened.Id, ct).ConfigureAwait(false) is not { } saved)
            settings["mcpPolicy"] = JsonSerializer.SerializeToElement(ApprovalGateService.ResolvePolicy(opened) == "Deny" ? "Deny" : "Prompt");
        else if (saved.Settings.TryGetValue("mcpPolicy", out var policy))
            settings["mcpPolicy"] = policy;
        else
            settings.Remove("mcpPolicy");

        return new ConnectionProfile { Id = opened.Id, Name = opened.Name, ProtocolId = opened.ProtocolId, Settings = settings };
    }

    /// <summary>
    /// Returns the gate's decision, which every gated tool reports in its response as <c>approval</c> (#228), so
    /// an agent can tell a person approving it at a prompt from policy allowing it. Throws
    /// <see cref="UnauthorizedAccessException"/> (surfaced to the agent as a normal tool error, not a crash) giving
    /// the reason if the gate denies the action.
    /// </summary>
    public async Task<ApprovalDecision> CheckAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct)
    {
        // Cancels waiting for another approval dialog and closes this call's dialog if it's already open (#423).
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _clientGone.Value);
        var decision = await gate.CheckAsync(action, profile, detail, waiting.Token).ConfigureAwait(false);
        if (!decision.Allowed)
            throw new UnauthorizedAccessException($"Denied by MCP approval policy for '{profile.Name}': {decision.DenialReason}.");
        return decision;
    }

    /// <summary><see cref="IApprovalGate.AskForConnectionAsync"/>, with the dialog closing if the client leaves.</summary>
    public async Task<(ApprovalDecision Decision, ConnectionProfile? Saved)> AskForConnectionAsync(NewConnectionDraft draft, CancellationToken ct)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct, _clientGone.Value);
        return await gate.AskForConnectionAsync(draft, waiting.Token).ConfigureAwait(false);
    }
}
