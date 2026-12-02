using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// What the main window gives every SFTP panel for its toolbar (issue #457): the layout, how it looks, and what the
/// toolbar's right-click menu does. The window replaces it whenever the saved layout changes.
/// </summary>
/// <param name="Layout">The buttons and separators, and the spacer that splits them around the path box.</param>
/// <param name="Options">Whether text shows on the buttons, and how big the icons are.</param>
/// <param name="Customise">Opens the Customise toolbar dialog.</param>
/// <param name="Reset">Goes back to the built-in layout and look.</param>
/// <param name="CanReset">Whether anything about the toolbar is saved, so that <paramref name="Reset"/> has something to do.</param>
internal sealed record ToolbarContext(ToolbarLayout Layout, ToolbarOptions Options, Action Customise, Action Reset, bool CanReset);

/// <summary>One button on the SFTP toolbar: an action, and which of its icon and text show.</summary>
internal sealed record SftpToolbarButton(UiAction Action, bool ShowIcon, bool ShowText, double IconSize)
{
    /// <summary>
    /// A button as <paramref name="options"/> and the action's own <see cref="UiAction.Compact"/> say. Turning labels
    /// off leaves the icon alone. Icons are 16 points by default, as they were before the toolbar was customisable.
    /// </summary>
    public static SftpToolbarButton For(UiAction action, ToolbarOptions options) => new(
        action,
        ShowIcon: !options.ShowLabels || action.Compact != CompactButton.TextOnly,
        ShowText: options.ShowLabels && action.Compact != CompactButton.IconOnly,
        IconSize: options.IconSize switch { ToolbarIconSize.Small => 13, ToolbarIconSize.Large => 22, _ => 16 });
}
