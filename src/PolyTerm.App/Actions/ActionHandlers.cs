namespace PolyTerm.App.Actions;

/// <summary>
/// What the actions in <see cref="ActionRegistry"/> do. The main window supplies these from the same
/// handlers its menu uses, so a menu item and its action can't drift apart.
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
    public required Action SendCtrlAltDelete { get; init; }
    public required Action Exit { get; init; }
}
