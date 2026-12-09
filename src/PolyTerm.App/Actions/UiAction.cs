using Avalonia.Input;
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
/// One UI action (issue #449): what the toolbar, the menu bar (issue #529) and the command palette show for it,
/// what it does, and its current state. The properties that follow the app's state raise change notifications, so
/// anything bound to them updates by itself. <see cref="ActionRegistry"/> holds every action and keeps that state current.
/// </summary>
public sealed partial class UiAction : ViewModelBase
{
    private string? _shortcut;

    /// <summary>
    /// Stable ID, <c>action.&lt;area&gt;.&lt;verb&gt;</c>. A public contract (toolbar layouts, menus and icon sets
    /// name actions by it): once shipped, an ID isn't renamed.
    /// </summary>
    public string Id { get; }

    /// <summary>What running the action does. It checks its own preconditions, so running it when it doesn't apply does nothing.</summary>
    public Action Execute { get; }

    /// <summary><see cref="Execute"/> as a command, for buttons and menu items. Whether one is enabled comes from <see cref="IsEnabled"/>.</summary>
    public IRelayCommand Command { get; }

    /// <summary>The short text under the toolbar icon.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuText))]
    private string _label;

    /// <summary>
    /// The text shown in menus, with its <c>_</c> access-key marker (issue #529). When null, <see cref="MenuText"/>
    /// falls back to <see cref="PaletteTitle"/>, then <see cref="Label"/>.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuText))]
    private string? _menuHeader;

    /// <summary>The menu header to show for this action: <see cref="MenuHeader"/> if set, else <see cref="PaletteTitle"/> or <see cref="Label"/>.</summary>
    public string MenuText => MenuHeader ?? PaletteTitle ?? Label;

    [ObservableProperty] private string _toolTip;

    /// <summary>
    /// Tooltip shown in menus while the action is disabled (for example why SFTP is unavailable), or null when the
    /// action is enabled or has no disabled explanation (issue #581).
    /// </summary>
    [ObservableProperty] private string? _disabledToolTip;

    /// <summary>The fallback glyph, shown if no icon set has <see cref="IconId"/>.</summary>
    [ObservableProperty] private string _glyph;

    /// <summary>The icon to show: the action's own <see cref="Id"/>, unless its state calls for another action's.</summary>
    [ObservableProperty] private string _iconId;

    /// <summary>Colour token for the icon (a <c>PolyTerm.…</c> resource key), or null for the normal text colour.</summary>
    [ObservableProperty] private string? _colorKey;

    [ObservableProperty] private bool _isEnabled = true;
    [ObservableProperty] private bool _isVisible = true;
    [ObservableProperty] private bool _isChecked;

    /// <summary>
    /// Whether the action shows a tooltip while disabled, for example to say why it is. Toolbar buttons show
    /// <see cref="ToolTip"/>; menu items without <see cref="ShowToolTipInMenu"/> show <see cref="DisabledToolTip"/>.
    /// </summary>
    public bool ShowToolTipWhenDisabled { get; init; }

    /// <summary>Whether a menu item built from this action shows <see cref="ToolTip"/> (beyond <see cref="ShowToolTipWhenDisabled"/>).</summary>
    public bool ShowToolTipInMenu { get; init; }

    /// <summary>The UI Automation ID of the action's toolbar button.</summary>
    public string AutomationId { get; init; }

    /// <summary>The command palette's text for the action, or null to leave it out of the palette.</summary>
    public string? PaletteTitle { get; init; }

    /// <summary>The command palette's group for the action.</summary>
    public string Category { get; init; } = "";

    /// <summary>The keyboard shortcut shown in menus and the command palette, if the action has one.</summary>
    public string? Shortcut
    {
        get => _shortcut;
        init
        {
            _shortcut = value;
            Gesture = value is null ? null : KeyGesture.Parse(value);
        }
    }

    /// <summary><see cref="Shortcut"/> parsed as an Avalonia <see cref="KeyGesture"/>, for menu items and window key handling.</summary>
    public KeyGesture? Gesture { get; private set; }

    /// <summary>Lists the action in the command palette only while <see cref="IsEnabled"/> is true. Other entries are always listed.</summary>
    public bool PaletteOnlyWhenEnabled { get; init; }

    /// <summary>
    /// Whether Customise toolbar offers the action (issue #454). False for actions that make little sense as a
    /// button, such as settings with no on state. It only decides what is offered: a saved layout that names the action
    /// still shows it, and the command palette lists it as usual.
    /// </summary>
    public bool OfferedOnToolbar { get; init; } = true;

    /// <summary>
    /// The toolbar Customise toolbar offers the action for (issue #457): <see cref="ToolbarLayoutStore.Main"/>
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
