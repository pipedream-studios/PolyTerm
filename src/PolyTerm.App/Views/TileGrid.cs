using Avalonia;
using Avalonia.Controls;

namespace PolyTerm.App.Views;

/// <summary>
/// Lays its children out as equal tiles, row by row, filling <see cref="ViewportHeight"/>. Where that would make them too
/// small to use, there are fewer columns, and the grid gets taller than the viewport, for a scroll viewer to scroll.
/// </summary>
public sealed class TileGrid : Panel
{
    public const double MinTileWidth  = 360;
    public const double MinTileHeight = 180;

    public static readonly StyledProperty<double> ViewportHeightProperty =
        AvaloniaProperty.Register<TileGrid, double>(nameof(ViewportHeight));

    static TileGrid() => AffectsMeasure<TileGrid>(ViewportHeightProperty);

    /// <summary>The height there is to fill. A panel in a scroll viewer isn't told.</summary>
    public double ViewportHeight
    {
        get => GetValue(ViewportHeightProperty);
        set => SetValue(ViewportHeightProperty, value);
    }

    /// <summary>How many columns to use, and each tile's size, for <paramref name="count"/> tiles in this much room.</summary>
    internal static (int Columns, Size Tile) Fit(int count, double width, double height)
    {
        if (count <= 0) return (1, default);
        var fits    = Math.Max(1, (int)(width / MinTileWidth));
        var columns = Math.Min((int)Math.Ceiling(Math.Sqrt(count)), fits);
        var rows    = (count + columns - 1) / columns;
        return (columns, new Size(width / columns, Math.Max(MinTileHeight, height / rows)));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? MinTileWidth : availableSize.Width;
        var (columns, tile) = Fit(Children.Count, width, ViewportHeight);
        foreach (var child in Children) child.Measure(tile);
        return new Size(width, (Children.Count + columns - 1) / columns * tile.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (columns, tile) = Fit(Children.Count, finalSize.Width, ViewportHeight);
        for (var i = 0; i < Children.Count; i++)
            Children[i].Arrange(new Rect(new Point(i % columns * tile.Width, i / columns * tile.Height), tile));
        return finalSize;
    }
}
