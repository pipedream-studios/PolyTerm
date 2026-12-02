using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// What editing a toolbar by dragging shares between the strip on the toolbar (<see cref="ToolbarEditStrip"/>) and
/// the palette window (<see cref="ToolbarPaletteWindow"/>): the tile that is dragged, and what is being dragged
/// (issue #473).
/// </summary>
internal static class ToolbarDrag
{
    /// <summary>What is being dragged: a palette tile (<see cref="StripIndex"/> -1), or the tile at that place on the toolbar.</summary>
    internal sealed record Source(ToolbarEntry Entry, int StripIndex)
    {
        public bool FromPalette => StripIndex < 0;
    }

    private static readonly DataFormat<string> Format = DataFormat.CreateStringApplicationFormat("polyterm.toolbar-entry");

    /// <summary>How far the pointer goes with the button down before it counts as a drag and not a click.</summary>
    private const double Threshold = 6;

    /// <summary>
    /// Set while a drag runs. Both windows are in this process, so what is dragged doesn't have to cross it: the
    /// data transfer only has to exist for the platform to start a drag.
    /// </summary>
    internal static Source? Current { get; private set; }

    /// <summary>
    /// A tile: the action's icon over its label. On the toolbar (<paramref name="indexOf"/> says where a tile is)
    /// it takes the room a live button does, with no box of its own, and a separator is the thin line and the
    /// spacer a gap. In the palette (no <paramref name="indexOf"/>) a separator and the spacer are labelled tiles.
    /// </summary>
    /// <param name="canDrag">Asked when a drag would start; a tile that can't be dragged now (the spacer, if there is one) stays put.</param>
    /// <param name="look">On the toolbar, the editor whose labels and icon size the tile follows, as the live buttons do (<see cref="ToolbarOptions"/>).</param>
    internal static Control CreateTile(ToolbarEntry entry, Func<Control, int>? indexOf, Func<bool>? canDrag = null, ToolbarEditor? look = null)
    {
        var onToolbar = indexOf is not null;
        var icon = new IconPresenter { IconId = entry.IconId, FallbackText = entry.Glyph, Size = 22, HorizontalAlignment = HorizontalAlignment.Center };
        var label = new TextBlock { Text = entry.Title, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        var tile = new Border
        {
            Padding = new Thickness(9, 5),
            MinWidth = 64,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = new StackPanel { Children = { icon, label } },
        };
        // The spacer's mark is a glyph that follows the icon size, so it doesn't hold the bar up when icons are small.
        var spacerMark = onToolbar && entry.IsSpacer
            ? new TextBlock
            {
                Text = entry.Glyph, FontSize = 18, Opacity = 0.6,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            }
            : null;
        if (onToolbar && look is not null && !entry.IsSeparator)
        {
            // The same sizes the live toolbar uses for Small, Normal and Large, and no label also drops the minimum width.
            void Apply()
            {
                var size = look.IconSize switch { ToolbarIconSize.Small => 16, ToolbarIconSize.Large => 30, _ => 22 };
                if (spacerMark is not null)
                {
                    spacerMark.FontSize = size * 0.8;
                    return;
                }
                // Small icons take less room round them too, as MainToolbar.axaml has it.
                var small = look.IconSize == ToolbarIconSize.Small;
                icon.Size = size;
                label.IsVisible = look.ShowLabels;
                label.Margin = new Thickness(0, small ? 1 : 2, 0, 0);
                tile.Padding = small ? new Thickness(6, 3) : new Thickness(9, 5);
                tile.MinWidth = !look.ShowLabels ? 0 : small ? 48 : 64;
            }
            void OnChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName is nameof(ToolbarEditor.ShowLabels) or nameof(ToolbarEditor.IconSize)) Apply();
            }
            Apply();
            tile.AttachedToVisualTree += (_, _) => { look.PropertyChanged += OnChanged; Apply(); };
            tile.DetachedFromVisualTree += (_, _) => look.PropertyChanged -= OnChanged;
        }
        if (onToolbar && entry.IsSeparator)
        {
            var line = new Border { Width = 1, Margin = new Thickness(0, 6), HorizontalAlignment = HorizontalAlignment.Center };
            line.Bind(Border.BackgroundProperty, line.GetResourceObservable("SystemControlBackgroundBaseMediumBrush"));
            tile.Padding = default;
            tile.MinWidth = 0;
            tile.Width = 15;
            tile.Child = line;
        }
        else if (onToolbar && entry.IsSpacer)
        {
            tile.MinWidth = 0;
            tile.Width = 44;
            tile.Child = spacerMark;
        }

        AutomationProperties.SetAutomationId(tile, $"ToolbarTile.{entry.Id}");
        AutomationProperties.SetName(tile, entry.Title);
        ToolTip.SetTip(tile, entry.Detail);
        tile.PointerEntered += (_, _) =>
        {
            if (tile.TryFindResource("PolyTerm.Toolbar.HoverBackground", tile.ActualThemeVariant, out var b) && b is IBrush brush)
                tile.Background = brush;
        };
        tile.PointerExited += (_, _) => tile.Background = Brushes.Transparent;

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
