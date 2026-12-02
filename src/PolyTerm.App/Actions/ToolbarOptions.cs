namespace PolyTerm.App.Actions;

/// <summary>How big a toolbar's icons are. <see cref="Normal"/> is how the main toolbar has always looked.</summary>
public enum ToolbarIconSize
{
    Small,
    Normal,
    Large,
}

/// <summary>
/// How a toolbar looks apart from which buttons it has (issue #454): whether the short text shows under each icon,
/// and how big the icons are. Saved beside the layout's items (see <see cref="ToolbarLayoutStore"/>).
/// </summary>
public sealed record ToolbarOptions(bool ShowLabels = true, ToolbarIconSize IconSize = ToolbarIconSize.Normal)
{
    /// <summary>Labels shown, normal icons: the toolbar as it has always looked.</summary>
    public static ToolbarOptions Default { get; } = new();

    /// <summary>Whether these are the defaults, which the settings file leaves out.</summary>
    public bool IsDefault => this == Default;
}
