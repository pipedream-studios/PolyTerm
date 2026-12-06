namespace PolyTerm.App.Actions;

/// <summary>How big a toolbar's icons are. <see cref="Normal"/> is how the main toolbar has always looked.</summary>
public enum ToolbarIconSize
{
    Small,
    Normal,
    Large,
}

/// <summary>
/// How much room there is round and between a toolbar's buttons (issue #478). It adds to the room that comes with
/// the icon size: <see cref="Normal"/> is the spacing each icon size has always had, and the others shrink or grow
/// it from there. <see cref="Views.ToolbarMetrics"/> has the numbers.
/// </summary>
public enum ToolbarSpacing
{
    Compact,
    Normal,
    Roomy,
}

/// <summary>
/// How a toolbar looks apart from which buttons it has (issues #454 and #478): whether the short text shows under
/// each icon, how big the icons are, and how much room there is round the buttons. Saved beside the layout's items
/// (see <see cref="ToolbarLayoutStore"/>).
/// </summary>
public sealed record ToolbarOptions(
    bool ShowLabels = true,
    ToolbarIconSize IconSize = ToolbarIconSize.Normal,
    ToolbarSpacing Spacing = ToolbarSpacing.Normal)
{
    /// <summary>Labels shown, normal icons and normal spacing: the toolbar as it has always looked.</summary>
    public static ToolbarOptions Default { get; } = new();

    /// <summary>Whether these are the defaults, which the settings file leaves out.</summary>
    public bool IsDefault => this == Default;
}
