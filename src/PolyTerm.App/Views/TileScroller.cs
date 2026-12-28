using Avalonia;
using Avalonia.Controls;

namespace PolyTerm.App.Views;

/// <summary>
/// Tells the <see cref="TileGrid"/> in its scroll viewer how much height there is, before that is measured. Finding out
/// from the scroll viewer afterwards would size every terminal twice, and each size is sent to the remote end.
/// </summary>
public sealed class TileScroller : Decorator
{
    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is ScrollViewer { Content: TileGrid grid } && !double.IsInfinity(availableSize.Height))
            grid.ViewportHeight = availableSize.Height;
        return base.MeasureOverride(availableSize);
    }
}
