using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// What stands in for the main toolbar's buttons while the toolbar is edited by dragging (issue #473): a tile for
/// each item of a <see cref="ToolbarEditor"/>, in order, with a dashed outline round each group (what comes before
/// the spacer, and what comes after it). The tiles take the room the live buttons do, and can't run anything.
/// </summary>
/// <remarks>
/// Drag tiles along the strip to move them. Drops from the palette window (<see cref="ToolbarPaletteWindow"/>) add
/// to the strip, and a blue line shows the gap a drop would go into. Nothing here saves anything: it edits the
/// editor, and the caller decides what to do with the result.
/// </remarks>
internal sealed class ToolbarEditStrip : Border
{
    private readonly ToolbarEditor _editor;
    private readonly ItemsControl _tiles;
    private readonly Grid _content;
    private readonly Canvas _groups = new() { IsHitTestVisible = false };
    private readonly Border _marker;
    private List<Rect> _groupRects = [];

    public ToolbarEditStrip(ToolbarEditor editor)
    {
        _editor = editor;
        _tiles = new ItemsControl
        {
            ItemsSource = editor.Current,
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
        };
        // A tile's place on the toolbar is asked for when a drag starts, as tiles move.
        _tiles.ItemTemplate = new FuncDataTemplate<ToolbarEntry>((entry, _) =>
            ToolbarDrag.CreateTile(entry, tile => tile.GetVisualParent() is Control c ? _tiles.IndexFromContainer(c) : -1, look: editor));
        _marker = new Border
        {
            Width = 3, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, IsVisible = false,
        };
        _marker.Bind(BackgroundProperty, _marker.GetResourceObservable("SystemControlHighlightAccentBrush"));
        _content = new Grid { MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left, Children = { _groups, _tiles, _marker } };

        Margin = new Thickness(4);
        Background = Brushes.Transparent;
        Child = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _content,
        };
        AutomationProperties.SetName(this, "Toolbar, being edited");

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => _marker.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);
        _tiles.LayoutUpdated += (_, _) => UpdateGroups();
    }

    /// <summary>The gap (0 to the item count) nearest <paramref name="x"/>, and where to draw the mark for it. <paramref name="x"/> is within the strip's content, so it counts scrolling.</summary>
    internal (int Gap, double X) GapAt(double x)
    {
        var count = _editor.Current.Count;
        double lastRight = 0;
        for (var i = 0; i < count; i++)
        {
            if (_tiles.ContainerFromIndex(i) is not { } c || c.TranslatePoint(new Point(0, 0), _content) is not { } p) continue;
            if (x < p.X + c.Bounds.Width / 2) return (i, p.X);
            lastRight = p.X + c.Bounds.Width;
        }
        return (count, lastRight);
    }

    /// <summary>Whether a drag of <paramref name="source"/> could land here. A second spacer can't.</summary>
    internal bool CanDrop(ToolbarDrag.Source source) =>
        !(source.FromPalette && source.Entry.IsSpacer && !_editor.CanAddSpacer);

    /// <summary>Does what dropping <paramref name="source"/> at <paramref name="x"/> does: moves a tile of the strip, or adds one from the palette.</summary>
    internal void Drop(ToolbarDrag.Source source, double x)
    {
        if (!CanDrop(source)) return;
        var gap = GapAt(x).Gap;
        if (!source.FromPalette) _editor.MoveToGap(source.StripIndex, gap);
        else if (source.Entry.IsSeparator) _editor.AddSeparatorAt(gap);
        else if (source.Entry.IsSpacer) _editor.AddSpacerAt(gap);
        else if (_editor.Available.Contains(source.Entry)) _editor.AddAt(source.Entry, gap);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (ToolbarDrag.Current is not { } source || !CanDrop(source))
        {
            e.DragEffects = DragDropEffects.None;
            _marker.IsVisible = false;
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        _marker.Margin = new Thickness(Math.Max(0, GapAt(e.GetPosition(_content).X).X - 1), 0, 0, 0);
        _marker.IsVisible = true;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        _marker.IsVisible = false;
        if (ToolbarDrag.Current is not { } source) return;
        Drop(source, e.GetPosition(_content).X);
        e.Handled = true;
    }

    /// <summary>
    /// Draws a dashed outline round each group of tiles: what is before the spacer, and what is after it. With no
    /// spacer there is one group, and with nothing on the toolbar an empty one to drop onto. The spacer is the gap
    /// between the two outlines.
    /// </summary>
    private void UpdateGroups()
    {
        var current = _editor.Current;
        // The strip is as tall as its tiles, so small icons with no labels make a short bar. Only an empty strip needs a height, to drop onto.
        var minHeight = current.Count == 0 ? 50 : 0;
        if (_content.MinHeight != minHeight) _content.MinHeight = minHeight;
        var spacer = -1;
        for (var i = 0; i < current.Count && spacer < 0; i++) if (current[i].IsSpacer) spacer = i;

        Rect? Span(int from, int to)
        {
            Rect? span = null;
            for (var i = from; i < to; i++)
            {
                if (_tiles.ContainerFromIndex(i) is not { } c || c.TranslatePoint(new Point(0, 0), _groups) is not { } p) continue;
                var r = new Rect(p, c.Bounds.Size);
                span = span is { } s ? s.Union(r) : r;
            }
            return span;
        }

        var rects = new List<Rect>();
        if (Span(0, spacer < 0 ? current.Count : spacer) is { } before) rects.Add(before);
        if (spacer >= 0 && Span(spacer + 1, current.Count) is { } after) rects.Add(after);
        if (rects.Count == 0) rects.Add(new Rect(0, 0, 160, 50));
        if (rects.SequenceEqual(_groupRects)) return;

        _groupRects = rects;
        _groups.Children.Clear();
        foreach (var r in rects)
        {
            var box = new Rectangle
            {
                Width = r.Width, Height = r.Height, RadiusX = 4, RadiusY = 4, StrokeThickness = 1, StrokeDashArray = [4, 3],
            };
            box.Bind(Shape.StrokeProperty, box.GetResourceObservable("SystemControlHighlightAccentBrush"));
            Canvas.SetLeft(box, r.X);
            Canvas.SetTop(box, r.Y);
            _groups.Children.Add(box);
        }
    }
}
