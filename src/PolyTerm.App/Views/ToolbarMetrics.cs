using Avalonia;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// How much room the toolbars' buttons take (issue #478), in one place: the live toolbars and the tiles that stand in
/// for their buttons while a toolbar is edited both take their numbers from here, so the bar being edited stays the
/// size of the real one. <see cref="ToolbarSpacing.Normal"/> gives the room each toolbar has always had.
/// </summary>
internal static class ToolbarMetrics
{
    /// <summary>
    /// The padding inside a main toolbar button. Small icons have always had less room round them than Normal and
    /// Large ones (issue #473), and the spacing shrinks or grows that.
    /// </summary>
    public static Thickness RibbonPadding(ToolbarOptions options) => (options.IconSize == ToolbarIconSize.Small, options.Spacing) switch
    {
        (true,  ToolbarSpacing.Compact) => new Thickness(3, 2),
        (true,  ToolbarSpacing.Roomy)   => new Thickness(9, 5),
        (true,  _)                      => new Thickness(6, 3),
        (false, ToolbarSpacing.Compact) => new Thickness(5, 3),
        (false, ToolbarSpacing.Roomy)   => new Thickness(13, 7),
        (false, _)                      => new Thickness(9, 5),
    };

    /// <summary>
    /// The least width of a main toolbar button, which keeps buttons with short labels from being narrow. With no
    /// labels a button is as wide as its icon and padding.
    /// </summary>
    public static double RibbonMinWidth(ToolbarOptions options) => !options.ShowLabels ? 0 : (options.IconSize == ToolbarIconSize.Small, options.Spacing) switch
    {
        (true,  ToolbarSpacing.Compact) => 40,
        (true,  ToolbarSpacing.Roomy)   => 56,
        (true,  _)                      => 48,
        (false, ToolbarSpacing.Compact) => 52,
        (false, ToolbarSpacing.Roomy)   => 76,
        (false, _)                      => 64,
    };

    /// <summary>The padding inside the main toolbar's <c>⋯</c> button, which shows no label and is the same for every icon size.</summary>
    public static Thickness OverflowPadding(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => new Thickness(6, 3),
        ToolbarSpacing.Roomy   => new Thickness(14, 7),
        _                      => new Thickness(10, 5),
    };

    /// <summary>The room either side of a separator's line on the main toolbar.</summary>
    public static double RibbonSeparatorGap(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => 3,
        ToolbarSpacing.Roomy   => 10,
        _                      => 6,
    };

    /// <summary>
    /// The padding inside an SFTP toolbar button. Only the sides change: the buttons stay as tall as the path box
    /// (<see cref="ToolbarDrag.SftpHeight"/>, issue #481).
    /// </summary>
    public static Thickness SftpPadding(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => new Thickness(3, 3),
        ToolbarSpacing.Roomy   => new Thickness(10, 3),
        _                      => new Thickness(6, 3),
    };

    /// <summary>The least width of an SFTP toolbar button.</summary>
    public static double SftpMinWidth(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => 24,
        ToolbarSpacing.Roomy   => 36,
        _                      => 30,
    };

    /// <summary>The room between two SFTP toolbar buttons, and between a button and the path box.</summary>
    public static double SftpGap(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => 1, // with none, neighbouring buttons ran together into one strip
        ToolbarSpacing.Roomy   => 4,
        _                      => 2,
    };

    /// <summary>The room either side of a separator's line on the SFTP toolbar.</summary>
    public static double SftpSeparatorGap(ToolbarSpacing spacing) => spacing switch
    {
        ToolbarSpacing.Compact => 2,
        ToolbarSpacing.Roomy   => 6,
        _                      => 4,
    };

    /// <summary>
    /// How wide a separator's tile is when the line either side has <paramref name="gap"/>: two points wider than the
    /// live separator, so it is easier to pick up.
    /// </summary>
    public static double SeparatorTileWidth(double gap) => 2 * gap + 3;
}
