using PolyTerm.App.Macros;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Actions;

/// <summary>
/// What the actions in <see cref="ActionRegistry"/> do. The main window supplies these once so the menu bar,
/// toolbar and command palette all run the same code.
/// </summary>
public sealed record ActionHandlers
{
    public required Action NewConnection { get; init; }
    public required Action QuickConnect { get; init; }
    public required Action NewLocalShell { get; init; }
    public required Action ToggleSftp { get; init; }
    public required Action StartRecording { get; init; }
    public required Action StopRecording { get; init; }
    public required Action ToggleRecordingPause { get; init; }
    public required Action ToggleBroadcast { get; init; }
    public required Action ToggleMultiview { get; init; }
    public required Action ManageMacros { get; init; }
    public required Action NewFolder { get; init; }
    public required Action ImportMRemoteNg { get; init; }
    public required Action ImportMobaXterm { get; init; }
    public required Action ThemeDark { get; init; }
    public required Action ThemeLight { get; init; }
    public required Action ThemeSystem { get; init; }
    public required Action McpPolicyPrompt { get; init; }
    public required Action McpPolicyAllow { get; init; }
    public required Action McpPolicyDeny { get; init; }
    public required Action McpRateLimit { get; init; }
    public required Action ToggleConnectionTree { get; init; }
    public required Action CloseActiveTab { get; init; }
    public required Action MoveTabLeft { get; init; }
    public required Action MoveTabRight { get; init; }
    public required Action MoveGroupLeft { get; init; }
    public required Action MoveGroupRight { get; init; }
    public required Action SendCtrlAltDelete { get; init; }
    public required Action DetachedSessions { get; init; }
    public required Action CommandPalette { get; init; }
    public required Action TerminalAppearance { get; init; }
    public required Action CustomiseToolbar { get; init; }
    public required Action CustomiseSftpToolbar { get; init; }
    public required Action ToggleCopyOnSelect { get; init; }
    public required Action ToggleKeepEndedTabs { get; init; }
    public required Action ToggleAskBeforeQuitting { get; init; }
    public required Action ToggleStartForAgents { get; init; }
    public required Action CheckForUpdates { get; init; }
    public required Action ToggleAutomaticUpdateChecks { get; init; }
    public required Action RemoveEveryoneCopy { get; init; }
    public required Action VaultSettings { get; init; }
    public required Action VaultLogIn { get; init; }
    public required Action OpenLogFolder { get; init; }
    public required Action About { get; init; }
    public required Action Exit { get; init; }

    /// <summary>Connects to a saved connection node (issue #530). Defaults to running the node's own <see cref="ConnectionNodeViewModel.ConnectCommand"/>.</summary>
    public Action<ConnectionNodeViewModel>? ConnectSaved { get; init; }

    /// <summary>Loads the saved macros for <c>action.macros.run</c> (issue #530). Defaults to an empty list when not supplied (for example in unit tests).</summary>
    public Func<IReadOnlyList<MacroDefinition>>? GetMacros { get; init; }

    /// <summary>Runs a saved macro against the active session (or broadcast when enabled, issue #530).</summary>
    public Action<MacroDefinition>? RunMacro { get; init; }
}
