using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// What the main window gives every SFTP panel for its toolbar (issue #457): the layout, how it looks, and what the
/// toolbar's right-click menu does. The window replaces it whenever the saved layout changes.
/// </summary>
/// <param name="Layout">The buttons and separators, and the spacer that splits them around the path box.</param>
/// <param name="Options">Whether text shows on the buttons, and how big the icons are.</param>
/// <param name="Customise">Starts editing the toolbar by dragging, on the panel given (issue #475).</param>
/// <param name="Reset">Goes back to the built-in layout and look.</param>
/// <param name="CanReset">Whether anything about the toolbar is saved, so that <paramref name="Reset"/> has something to do.</param>
internal sealed record ToolbarContext(ToolbarLayout Layout, ToolbarOptions Options, Action<SftpBrowserView> Customise, Action Reset, bool CanReset);

/// <summary>One button on the SFTP toolbar: an action, and which of its icon and text show.</summary>
internal sealed record SftpToolbarButton(UiAction Action, bool ShowIcon, bool ShowText, double IconSize)
{
    /// <summary>A button as <paramref name="options"/> and the action's own <see cref="UiAction.Compact"/> say (<see cref="Look"/>).</summary>
    public static SftpToolbarButton For(UiAction action, ToolbarOptions options)
    {
        var (showIcon, showText, iconSize) = Look(action.Compact, options);
        return new(action, showIcon, showText, iconSize);
    }

    /// <summary>
    /// Which of the icon and text a button shows, and how big the icon is. Turning labels off leaves the icon alone.
    /// Icons are 16 points by default, as they were before the toolbar was customisable. The tiles that stand in for
    /// the buttons while the toolbar is edited look the same (issue #475).
    /// </summary>
    public static (bool ShowIcon, bool ShowText, double IconSize) Look(CompactButton compact, ToolbarOptions options) => (
        !options.ShowLabels || compact != CompactButton.TextOnly,
        options.ShowLabels && compact != CompactButton.IconOnly,
        options.IconSize switch { ToolbarIconSize.Small => 13, ToolbarIconSize.Large => 22, _ => 16 });
}
