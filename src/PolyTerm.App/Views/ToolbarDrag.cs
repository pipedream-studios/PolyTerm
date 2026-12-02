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
        var tile = new Border
        {
            Padding = new Thickness(8, 5),
            MinWidth = 64,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Gray,
            Background = Brushes.Transparent,
            Margin = new Thickness(2),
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
