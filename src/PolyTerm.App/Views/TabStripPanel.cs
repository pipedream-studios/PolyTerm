using Avalonia;
using Avalonia.Controls;

namespace PolyTerm.App.Views;

/// <summary>
/// Lays out the session tabs: a <see cref="WrapPanel"/> that always places its tabs again after measuring them.
/// </summary>
/// <remarks>
/// Avalonia (12.2) doesn't do that by itself. When a tab's width and the space for the whole tab area change in the
/// same layout pass, as when ungrouping the broadcast target removes the group's name and the broadcast bar together,
/// the tabs are measured again from above, which doesn't mark this panel as needing to place them. Its own place hasn't
/// changed either, so the tabs would keep their old widths and positions.
/// </remarks>
public sealed class TabStripPanel : WrapPanel
{
    protected override Type StyleKeyOverride => typeof(WrapPanel);

    protected override Size MeasureOverride(Size constraint)
    {
        InvalidateArrange();
        return base.MeasureOverride(constraint);
    }
}
