using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Actions;

/// <summary>
/// What an action's button shows on a compact toolbar (issue #457), by default. Turning labels off for the toolbar
/// shows only the icon on every button.
/// </summary>
public enum CompactButton
{
    IconAndText,
    IconOnly,
    TextOnly,
}

/// <summary>
/// One UI action (issue #449): what the toolbar and the command palette show for it, what it does, and its
/// current state. The properties that follow the app's state raise change notifications, so anything bound
/// to them updates by itself. <see cref="ActionRegistry"/> holds every action and keeps that state current.
/// </summary>
public sealed partial class UiAction : ViewModelBase
{
    /// <summary>
    /// Stable ID, <c>action.&lt;area&gt;.&lt;verb&gt;</c>. A public contract (toolbar layouts and icon sets
    /// name actions by it): once shipped, an ID isn't renamed.
    /// </summary>
    public string Id { get; }

    /// <summary>What running the action does. It checks its own preconditions, so running it when it doesn't apply does nothing.</summary>
    public Action Execute { get; }

    /// <summary><see cref="Execute"/> as a command, for buttons. Whether a button is enabled comes from <see cref="IsEnabled"/>.</summary>
    public IRelayCommand Command { get; }

    /// <summary>The short text under the toolbar icon.</summary>
    [ObservableProperty] private string _label;

    [ObservableProperty] private string _toolTip;

    /// <summary>The fallback glyph, shown if no icon set has <see cref="IconId"/>.</summary>
    [ObservableProperty] private string _glyph;

    /// <summary>The icon to show: the action's own <see cref="Id"/>, unless its state calls for another action's.</summary>
    [ObservableProperty] private string _iconId;

    /// <summary>Colour token for the icon (a <c>PolyTerm.…</c> resource key), or null for the normal text colour.</summary>
    [ObservableProperty] private string? _colorKey;

    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isChecked;

    /// <summary>Whether <see cref="ToolTip"/> also shows while the action is disabled, for example to say why it is.</summary>
    public bool ShowToolTipWhenDisabled { get; init; }

    /// <summary>The UI Automation ID of the action's toolbar button.</summary>
    public string AutomationId { get; init; }

    /// <summary>The command palette's text for the action, or null to leave it out of the palette.</summary>
    public string? PaletteTitle { get; init; }

    /// <summary>The command palette's group for the action.</summary>
    public string Category { get; init; } = "";

    /// <summary>The keyboard shortcut the command palette shows, if the action has one.</summary>
    public string? Shortcut { get; init; }

    /// <summary>Lists the action in the command palette only while <see cref="IsEnabled"/> is true. Other entries are always listed.</summary>
    public bool PaletteOnlyWhenEnabled { get; init; }

    /// <summary>
    /// Whether the Customise toolbar dialog offers the action (issue #454). False for actions that make little sense as a
    /// button, such as settings with no on state. It only decides what is offered: a saved layout that names the action
    /// still shows it, and the command palette lists it as usual.
    /// </summary>
    public bool OfferedOnToolbar { get; init; } = true;

    /// <summary>
    /// The toolbar the Customise toolbar dialog offers the action for (issue #457): <see cref="ToolbarLayoutStore.Main"/>
    /// or <see cref="ToolbarLayoutStore.Sftp"/>. Only what is offered depends on it: a saved layout that names the
    /// action shows it on any toolbar.
    /// </summary>
    public string Toolbar { get; init; } = ToolbarLayoutStore.Main;

    /// <summary>What the action's button shows on a compact toolbar, where text sits beside the icon (the SFTP browser's).</summary>
    public CompactButton Compact { get; init; } = CompactButton.IconAndText;

    public UiAction(string id, string label, string toolTip, string glyph, Action execute)
    {
        Id           = id;
        Execute      = execute;
        Command      = new RelayCommand(execute);
        AutomationId = $"ToolbarButton.{id}";
        _label       = label;
        _toolTip     = toolTip;
        _glyph       = glyph;
        _iconId      = id;
    }
}
