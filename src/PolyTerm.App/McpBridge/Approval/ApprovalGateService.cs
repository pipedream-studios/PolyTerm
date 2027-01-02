using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Approval;

/// <summary>
/// Resolves an MCP action's approval policy — per-connection override (<c>Settings["mcpPolicy"]</c>)
/// first, else the global default (<see cref="AppSettings.McpApprovalPolicy"/>) — and, when the
/// resolved policy is <c>"Prompt"</c> (the default when nothing is explicitly configured on either),
/// blocks on a real modal confirmation shown on the UI thread, reusing the same <see cref="ConfirmDialog"/>
/// <c>SftpBrowserView</c> uses for delete confirmations — with an action-appropriate button label and
/// styling per <see cref="McpAction"/> (e.g. "Delete"/red for <see cref="McpAction.SftpDelete"/>, but
/// a plain "Run"/"Connect"/etc. for non-destructive actions) rather than SFTP's hardcoded "Delete".
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "A SemaphoreSlim only holds something to dispose once AvailableWaitHandle is read, which nothing here does.")]
internal sealed class ApprovalGateService : IApprovalGate
{
    private readonly ILogger<ApprovalGateService> _logger;
    private readonly Func<McpAction, ConnectionProfile, string, CancellationToken, Task<ApprovalDecision>> _prompt;

    // One approval dialog at a time (issue #414). Calls run concurrently, and a pile of modal dialogs invites
    // clicking through them without reading which one is on top.
    private readonly SemaphoreSlim _dialogTurn = new(1, 1);

    private readonly Func<NewConnectionDraft, CancellationToken, Task<(ApprovalDecision, ConnectionProfile?)>> _askForConnection;

    public ApprovalGateService(ILogger<ApprovalGateService> logger) : this(logger, PromptAsync, ShowNewConnectionAsync) { }

    /// <summary>
    /// <paramref name="prompt"/> and <paramref name="askForConnection"/> stand in for the dialogs, so that
    /// <c>PolyTerm.App.Tests</c> can answer them.
    /// </summary>
    internal ApprovalGateService(ILogger<ApprovalGateService> logger,
        Func<McpAction, ConnectionProfile, string, CancellationToken, Task<ApprovalDecision>> prompt,
        Func<NewConnectionDraft, CancellationToken, Task<(ApprovalDecision, ConnectionProfile?)>>? askForConnection = null)
    {
        _logger = logger;
        _prompt = prompt;
        _askForConnection = askForConnection ?? ShowNewConnectionAsync;
    }

    public async Task<ApprovalDecision> CheckAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct = default)
    {
        var decision = ResolvePolicy(profile) switch
        {
            "Allow" => ApprovalDecision.ByPolicy("Allow"),
            "Deny"  => ApprovalDecision.ByPolicy("Deny"),
            _       => await PromptInTurnAsync(action, profile, detail, ct).ConfigureAwait(false), // "Prompt" or anything unrecognized
        };

        // Not what was asked: that's in the audit log, which is the one place that has to leave out secrets (issue #831).
        _logger.LogInformation("MCP approval: {Action} on '{Profile}' -> {Decision} (policy={Policy}, decided_by={DecidedBy}), call {Call} in mcp-audit.log",
            action, profile.Name, decision.Allowed ? "allowed" : "denied", decision.Policy, decision.DecidedBy, McpAuditCall.Current?.Id);

        return decision;
    }

    /// <summary>
    /// Per-connection <c>Settings["mcpPolicy"]</c> wins if it's explicitly "Allow"/"Deny"/"Prompt".
    /// Otherwise falls back to the global default. Note: <c>InheritanceMask.Settings</c> currently
    /// inherits <c>"username"</c> only, not <c>"mcpPolicy"</c> — this only ever looks at the
    /// profile's own setting, not an ancestor folder's.
    /// Internal (not private) so <c>PolyTerm.App.Tests</c> can exercise it directly.
    /// </summary>
    internal static string ResolvePolicy(ConnectionProfile profile)
    {
        if (profile.Settings.TryGetValue("mcpPolicy", out var element) && element.ValueKind == JsonValueKind.String)
        {
            var value = element.GetString();
            if (value is "Allow" or "Deny" or "Prompt")
                return value;
        }

        return App.Settings.McpApprovalPolicy;
    }

    /// <summary>
    /// Shows the dialog once no other approval dialog is open. Cancelling <paramref name="ct"/> drops the wait
    /// if the dialog hasn't opened yet, and closes it if it's already open (issue #423).
    /// </summary>
    private async Task<ApprovalDecision> PromptInTurnAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct)
    {
        await _dialogTurn.WaitAsync(ct).ConfigureAwait(false);
        try { return await _prompt(action, profile, detail, ct).ConfigureAwait(false); }
        finally { _dialogTurn.Release(); }
    }

    public async Task<(ApprovalDecision Decision, ConnectionProfile? Saved)> AskForConnectionAsync(NewConnectionDraft draft, CancellationToken ct = default)
    {
        (ApprovalDecision Decision, ConnectionProfile? Saved) answer;
        if (App.Settings.McpApprovalPolicy == "Deny")
        {
            answer = (ApprovalDecision.ByPolicy("Deny"), null);
        }
        else
        {
            await _dialogTurn.WaitAsync(ct).ConfigureAwait(false);
            try { answer = await _askForConnection(draft, ct).ConfigureAwait(false); }
            finally { _dialogTurn.Release(); }
        }

        _logger.LogInformation("MCP connection_create: '{Name}' ({Protocol}, {Host}) -> {Result} (policy={Policy}, decided_by={DecidedBy}), call {Call} in mcp-audit.log",
            draft.Name, draft.ProtocolId, draft.Host, answer.Saved is { } saved ? $"saved as {saved.Id}" : "not saved",
            answer.Decision.Policy, answer.Decision.DecidedBy, McpAuditCall.Current?.Id);
        return answer;
    }

    private static async Task<(ApprovalDecision, ConnectionProfile?)> ShowNewConnectionAsync(NewConnectionDraft draft, CancellationToken ct) =>
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;
            if (owner?.Connections.NewConnectionDialog(protocolId: null, draft) is not { } dialog)
                return (ApprovalDecision.NoWindowToPrompt, (ConnectionProfile?)null); // fail closed, as above

            var saved = await ShowNewConnectionAsync(dialog, owner, ct);
            return (ApprovalDecision.ByUser(saved is not null), saved);
        }).ConfigureAwait(false);

    /// <summary>
    /// Shows <paramref name="dialog"/> modally on <paramref name="owner"/> and returns what the user saved, or null.
    /// Cancelling <paramref name="ct"/> closes it, and throws unless the connection had been saved by then: the client
    /// has to hear of one that exists. Internal so <c>PolyTerm.App.Tests</c> can test it under <c>Avalonia.Headless</c>.
    /// </summary>
    internal static async Task<ConnectionProfile?> ShowNewConnectionAsync(NewConnectionWindow dialog, Avalonia.Controls.Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var vm = (NewConnectionViewModel)dialog.DataContext!;

        var closed = false;
        dialog.Closed += (_, _) => closed = true;
        await using (ct.Register(() => Dispatcher.UIThread.Post(() => { if (!closed) dialog.Close(); })))
            await dialog.ShowDialog(owner);

        // Closed while it was still saving, such as during a slow keychain: whether it was saved isn't known until that ends.
        if (vm.SaveCommand.ExecutionTask is { IsCompleted: false } saving)
            await saving.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);

        if (vm.SavedProfile is null) ct.ThrowIfCancellationRequested();
        return vm.SavedProfile;
    }

    private static async Task<ApprovalDecision> PromptAsync(McpAction action, ConnectionProfile profile, string detail, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var title   = "MCP approval required";
        var message = $"An AI agent wants to {Describe(action)} on \"{profile.Name}\":";

        var (actionLabel, destructive) = ButtonStyleFor(action);

        // Avalonia's Dispatcher.InvokeAsync<Task<TResult>> flattens the inner task automatically —
        // this already awaits the dialog closing, not just the callback being dispatched.
        var approved = await Dispatcher.UIThread.InvokeAsync(() =>
        {
            ct.ThrowIfCancellationRequested();
            var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
            return owner is null
                ? Task.FromResult<bool?>(null) // no window to own the dialog — fail closed rather than block forever
                : ShowDialogAsync(new ConfirmDialog(title, message, actionLabel, destructive, PromptText.Readable(detail)), owner, ct);
        }).ConfigureAwait(false);

        return approved is { } answer ? ApprovalDecision.ByUser(answer) : ApprovalDecision.NoWindowToPrompt;
    }

    /// <summary>
    /// Shows <paramref name="dialog"/> modally on <paramref name="owner"/>, closing it if <paramref name="ct"/> is
    /// cancelled while it's open (issue #423). Internal so <c>PolyTerm.App.Tests</c> can test it under
    /// <c>Avalonia.Headless</c>.
    /// </summary>
    internal static async Task<bool?> ShowDialogAsync(ConfirmDialog dialog, Avalonia.Controls.Window owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var closed = false;
        dialog.Closed += (_, _) => closed = true;

        await using var registration = ct.Register(() =>
            Dispatcher.UIThread.Post(() =>
            {
                if (!closed)
                    dialog.Close(false);
            }));

        var answer = await dialog.ShowDialog<bool>(owner);
        ct.ThrowIfCancellationRequested();
        return answer;
    }

    private static string Describe(McpAction action) => action switch
    {
        McpAction.ConnectionOpen    => "open a new connection",
        McpAction.TerminalExecute   => "run a command",
        McpAction.TerminalSendKeys  => "send keystrokes",
        McpAction.SftpWrite         => "write a file",
        McpAction.SftpDelete        => "delete a file",
        McpAction.SftpRename        => "rename/move a file",
        McpAction.FramebufferClick  => "click on the remote desktop",
        McpAction.FramebufferType   => "type text into the remote desktop",
        McpAction.FramebufferKey    => "send a key to the remote desktop",
        McpAction.FramebufferResize => "resize the remote desktop",
        McpAction.WebNavigate       => "open a web address",
        McpAction.WebInvokeScript   => "run a script in the web page",
        _                           => "perform an action",
    };

    /// <summary>Only <see cref="McpAction.SftpDelete"/> is actually destructive — everything else gets a plain button instead of <see cref="ConfirmDialog"/>'s default "Delete"/red styling.</summary>
    private static (string ActionLabel, bool Destructive) ButtonStyleFor(McpAction action) => action switch
    {
        McpAction.ConnectionOpen    => ("Connect", false),
        McpAction.TerminalExecute   => ("Run", false),
        McpAction.TerminalSendKeys  => ("Send", false),
        McpAction.SftpWrite         => ("Write", false),
        McpAction.SftpDelete        => ("Delete", true),
        McpAction.SftpRename        => ("Rename", false),
        McpAction.FramebufferClick  => ("Click", false),
        McpAction.FramebufferType   => ("Type", false),
        McpAction.FramebufferKey    => ("Send", false),
        McpAction.FramebufferResize => ("Resize", false),
        McpAction.WebNavigate       => ("Open", false),
        McpAction.WebInvokeScript   => ("Run", false),
        _                           => ("Approve", false),
    };
}
