using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// SPIKE #473: what the on-toolbar editing shares between the edit strip in the main window and the palette
/// window: the tile that is dragged, and what is being dragged. Throwaway.
/// </summary>
internal static class ToolbarDrag
{
    /// <summary>What is being dragged: a palette tile (<see cref="StripIndex"/> -1) or a tile on the toolbar.</summary>
    internal sealed record Source(ToolbarEntry Entry, int StripIndex);

    private static readonly DataFormat<string> Format = DataFormat.CreateStringApplicationFormat("polyterm.toolbar-entry");
    private const double Threshold = 6;

    /// <summary>Set while a drag runs. Both windows are this process, so no data has to cross.</summary>
    internal static Source? Current { get; private set; }

    /// <summary>A tile: the action's icon over its label. <paramref name="indexOf"/> says where it is on the toolbar, or is null in the palette.</summary>
    internal static Control CreateTile(ToolbarEntry entry, Func<Control, int>? indexOf, Func<bool>? canDrag = null)
    {
        // On the toolbar (indexOf is set) a tile takes the room the live button does, with no box of its own: a
        // separator is the thin line and the spacer a gap. The palette's tiles are the same, but the lines and gap
        // have labels there, so they can be told apart.
        var onToolbar = indexOf is not null;
        var tile = new Border
        {
            Padding = new Thickness(9, 5),
            MinWidth = 64,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel
            {
                Children =
                {
                    new IconPresenter { IconId = entry.IconId, FallbackText = entry.Glyph, Size = 22, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = entry.Title, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) },
                },
            },
        };
        if (onToolbar && entry.IsSeparator)
        {
            tile.Padding = default;
            tile.MinWidth = 0;
            tile.Width = 15;
            tile.Child = new Border { Width = 1, Margin = new Thickness(0, 6), HorizontalAlignment = HorizontalAlignment.Center, Background = Brushes.Gray };
        }
        else if (onToolbar && entry.IsSpacer)
        {
            tile.MinWidth = 0;
            tile.Width = 44;
            tile.Child = new TextBlock { Text = "⇹", FontSize = 18, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        }
        tile.PointerEntered += (_, _) =>
        {
            if (tile.TryFindResource("PolyTerm.Toolbar.HoverBackground", tile.ActualThemeVariant, out var b) && b is IBrush brush) tile.Background = brush;
        };
        tile.PointerExited += (_, _) => tile.Background = Brushes.Transparent;
        ToolTip.SetTip(tile, entry.Title);

        PointerPressedEventArgs? pressed = null;
        Point at = default;
        tile.PointerPressed += (_, e) =>
        {
            pressed = e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed ? e : null;
            at = e.GetPosition(tile);
        };
        tile.PointerReleased += (_, _) => pressed = null;
        tile.PointerMoved += async (_, e) =>
        {
            if (pressed is not { } args) return;
            if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) { pressed = null; return; }
            var d = e.GetPosition(tile) - at;
            if (Math.Abs(d.X) < Threshold && Math.Abs(d.Y) < Threshold) return;
            pressed = null;
            if (canDrag is not null && !canDrag()) return;

            Current = new Source(entry, indexOf?.Invoke(tile) ?? -1);
            var item = new DataTransferItem();
            item.Set(Format, entry.Id);
            var transfer = new DataTransfer();
            transfer.Add(item);
            tile.Opacity = 0.4;
            try { await DragDrop.DoDragDropAsync(args, transfer, DragDropEffects.Move); }
            finally { tile.Opacity = 1; Current = null; }
        };
        return tile;
    }
}
