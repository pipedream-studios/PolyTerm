using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// What stands in for a toolbar's buttons while the toolbar is edited by dragging (issues #473 and #475): a tile
/// for each item of a <see cref="ToolbarEditor"/>, in order, with a dashed outline round each group (what comes
/// before the spacer, and what comes after it). The tiles take the room the live buttons do, and can't run anything.
/// </summary>
/// <remarks>
/// Drag tiles along the strip to move them. Drops from the palette window (<see cref="ToolbarPaletteWindow"/>) add
/// to the strip, and a blue line shows the gap a drop would go into. The keys do the same (issue #477, see
/// <see cref="OnKeyDown"/>). Nothing here saves anything: it edits the editor, and the caller decides what to do
/// with the result.
/// <para>
/// On the main toolbar the tiles sit from the left and the spacer is a small gap. On the SFTP toolbar
/// (<see cref="ToolbarEditor.IsSftp"/>) the strip lays out as the bar does: it fills the bar's width, and the
/// spacer is the path box's tile, which takes the room the other tiles leave.
/// </para>
/// </remarks>
internal sealed class ToolbarEditStrip : Border
{
    private readonly ToolbarEditor _editor;
    private readonly ItemsControl _tiles;
    private readonly Grid _content;
    private readonly Canvas _groups = new() { IsHitTestVisible = false };
    private readonly Border _marker;
    private readonly Border _gapMark;
    private readonly double _emptyHeight;
    private List<Rect> _groupRects = [];

    public ToolbarEditStrip(ToolbarEditor editor)
    {
        _editor = editor;
        var sftp = editor.IsSftp;
        _emptyHeight = sftp ? ToolbarDrag.SftpHeight : 50;
        _tiles = new ItemsControl
        {
            ItemsSource = editor.Current,
            ItemsPanel = sftp
                ? new FuncTemplate<Panel?>(() => new SpacerFillPanel())
                : new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
        };
        // A tile's place on the toolbar is asked for when a drag starts, as tiles move.
        _tiles.ItemTemplate = new FuncDataTemplate<ToolbarEntry>((entry, _) =>
            ToolbarDrag.CreateTile(entry, tile => tile.GetVisualParent() is Control c ? _tiles.IndexFromContainer(c) : -1, look: editor));
        _marker = new Border
        {
            Width = 3, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, IsVisible = false,
        };
        _marker.Bind(BackgroundProperty, _marker.GetResourceObservable("SystemControlHighlightAccentBrush"));
        // On the SFTP toolbar the content is stretched to the bar's width (wider only when it has to scroll), so
        // the path box's tile can fill what is left.
        _content = new Grid
        {
            MinWidth = 160, HorizontalAlignment = sftp ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            Children = { _groups, _tiles, _marker },
        };

        // The SFTP bar has its own margin round the strip.
        Margin = sftp ? default : new Thickness(4);
        Background = Brushes.Transparent;
        Child = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _content,
        };
        AutomationProperties.SetName(this, "Toolbar, being edited");
        // Tab reaches the tiles once, at the one last chosen; the arrow keys go between them (issue #477).
        AutomationProperties.SetName(_tiles, "Toolbar, being edited");
        AutomationProperties.SetControlTypeOverride(_tiles, Avalonia.Automation.Peers.AutomationControlType.List);
        KeyboardNavigation.SetTabNavigation(_tiles, KeyboardNavigationMode.Once);
        _gapMark = new Border
        {
            Width = 3, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false, IsVisible = false,
        };
        _gapMark.Bind(BackgroundProperty, _gapMark.GetResourceObservable("SystemControlHighlightAccentBrush"));
        _content.Children.Add(_gapMark);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, (_, _) => _marker.IsVisible = false);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(KeyDownEvent, OnKeyDown);
        AddHandler(GotFocusEvent, OnGotFocus);
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarEditor.Chosen)) UpdateChosen();
        };
        _tiles.LayoutUpdated += (_, _) =>
        {
            UpdateGroups();
            UpdateChosen();
        };
    }

    /// <summary>What this strip edits.</summary>
    internal ToolbarEditor Editor => _editor;

    /// <summary>The tile at <paramref name="index"/> on the strip, if it has been made.</summary>
    internal ToolbarTile? TileAt(int index) =>
        _tiles.ContainerFromIndex(index) is { } c ? c as ToolbarTile ?? c.GetVisualDescendants().OfType<ToolbarTile>().FirstOrDefault() : null;

    private int IndexOf(ToolbarTile tile) =>
        tile.GetVisualParent() is Control c ? _tiles.IndexFromContainer(c) : -1;

    /// <summary>
    /// Gives keyboard focus to the <see cref="ToolbarEditor.Chosen"/> tile, or the first if none is chosen, once
    /// the strip has caught up with the editor (a moved tile is made again). Returns false if the strip is empty.
    /// </summary>
    /// <remarks>
    /// The tile is the chosen one as this is called. A window that activates gives the keys back to the tile that
    /// last had them, which chooses it: on Windows that happens before the keys get here, and elsewhere it may
    /// happen after. Adding from the palette moves the chosen button meanwhile, so that tile is often the wrong one.
    /// So the keys go to the chosen tile now and, when <paramref name="activating"/> (the caller is about to activate
    /// the window), again once the window has activated.
    /// </remarks>
    internal bool FocusChosen(bool activating = false)
    {
        if (_editor.Current.Count == 0) return false;
        if (_editor.Chosen < 0) _editor.Chosen = 0;
        var target = _editor.Chosen;
        _focusOnActivate = activating ? target : -1;
        Dispatcher.UIThread.Post(() => FocusTile(target), DispatcherPriority.Loaded);
        return true;
    }

    /// <summary>The tile to give the keys to once the window activates, or -1.</summary>
    private int _focusOnActivate = -1;

    private void FocusTile(int index)
    {
        if (TileAt(index) is { } tile) tile.FocusAs(NavigationMethod.Directional);
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_focusOnActivate < 0) return;
        var target = _focusOnActivate;
        _focusOnActivate = -1;
        // After the window has given the keys back to the tile it remembers.
        Dispatcher.UIThread.Post(() => FocusTile(target), DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is WindowBase window) window.Activated += OnWindowActivated;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is WindowBase window) window.Activated -= OnWindowActivated;
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>A tile that gets focus from the keyboard becomes the chosen one. A click doesn't choose: it may start a drag.</summary>
    private void OnGotFocus(object? sender, FocusChangedEventArgs e)
    {
        if (e.NavigationMethod is NavigationMethod.Pointer || e.Source is not ToolbarTile tile) return;
        var index = IndexOf(tile);
        if (index >= 0) _editor.Chosen = index;
    }

    /// <summary>
    /// The keys on a tile (issue #477): Left and Right (and Up and Down) go to the tile before or after it, Home and
    /// End to the first and last, Alt with an arrow moves it, Delete or Backspace takes it off, and F6 or Escape
    /// goes to the palette.
    /// </summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not ToolbarTile tile || IndexOf(tile) is var index && index < 0) return;
        var count = _editor.Current.Count;
        var entry = _editor.Current[index];
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        switch (e.Key)
        {
            case Key.Left or Key.Up or Key.Right or Key.Down when alt:
                _editor.Chosen = index;
                var to = e.Key is Key.Left or Key.Up ? _editor.MoveUp(index) : _editor.MoveDown(index);
                if (to == index)
                {
                    Announce(to == 0 ? $"{entry.Title} is first already." : $"{entry.Title} is last already.");
                    break;
                }
                FocusChosen();
                Announce($"Moved {entry.Title} to {to + 1} of {count}.");
                break;
            case Key.Left or Key.Up:
                Choose(index - 1);
                break;
            case Key.Right or Key.Down:
                Choose(index + 1);
                break;
            case Key.Home:
                Choose(0);
                break;
            case Key.End:
                Choose(count - 1);
                break;
            case Key.Delete or Key.Back:
                _editor.Chosen = index;
                _editor.Remove(index);
                Announce($"Took {entry.Title} off the toolbar.");
                if (!FocusChosen()) Palette()?.FocusTiles();
                break;
            // Escape goes back to the palette like F6, rather than cancelling: one key shouldn't throw every change
            // away. A second Escape, in the palette, is its Cancel.
            case Key.F6 or Key.Escape:
                if (Palette() is { } palette)
                {
                    palette.Activate();
                    palette.FocusTiles();
                }
                break;
            default:
                return;
        }
        e.Handled = true;

        void Choose(int i)
        {
            if (i < 0 || i >= count) return;
            _editor.Chosen = i;
            FocusChosen();
        }
    }

    /// <summary>The palette window that edits the same toolbar, which the main window owns.</summary>
    private ToolbarPaletteWindow? Palette() =>
        (TopLevel.GetTopLevel(this) as Window)?.OwnedWindows.OfType<ToolbarPaletteWindow>().FirstOrDefault(p => p.Editor == _editor);

    private void Announce(string text) => Palette()?.Announce(text);

    /// <summary>
    /// Marks the chosen tile with a ring, and while the keys are in the palette, the gap after it with a line,
    /// which is where the palette adds. Each tile also says where it is, for screen readers ("3 of 9").
    /// </summary>
    private void UpdateChosen()
    {
        var count = _editor.Current.Count;
        for (var i = 0; i < count; i++)
        {
            if (TileAt(i) is not { } tile) continue;
            tile.IsChosen = i == _editor.Chosen;
            if (AutomationProperties.GetPositionInSet(tile) != i + 1) AutomationProperties.SetPositionInSet(tile, i + 1);
            if (AutomationProperties.GetSizeOfSet(tile) != count) AutomationProperties.SetSizeOfSet(tile, count);
        }
        Point? gap = null;
        if (_editor.Chosen >= 0 && !IsKeyboardFocusWithin && TileAt(_editor.Chosen) is { } chosen)
            gap = chosen.TranslatePoint(new Point(chosen.Bounds.Width, 0), _content);
        if (gap is { } at)
        {
            var margin = new Thickness(Math.Max(0, at.X - 1), 0, 0, 0);
            if (_gapMark.Margin != margin) _gapMark.Margin = margin;
        }
        if (_gapMark.IsVisible != gap.HasValue) _gapMark.IsVisible = gap.HasValue;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsKeyboardFocusWithinProperty) UpdateChosen();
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
        else if (source.Entry.IsParameterisedTemplate)
        {
            // Post so the platform drag-and-drop operation finishes before opening the modal picker.
            var actionId = source.Entry.Id;
            Dispatcher.UIThread.Post(() => _ = DropParameterisedAsync(actionId, gap));
        }
        else if (_editor.Available.Contains(source.Entry)) _editor.AddAt(source.Entry, gap);
    }

    private async Task DropParameterisedAsync(string actionId, int gap)
    {
        if (Palette() is not { } palette) return;
        var choice = await palette.PickParameterAsync(actionId);
        if (choice is null) return;
        var at = _editor.AddParameterisedAt(actionId, choice, gap);
        if (at < 0)
        {
            Announce($"{choice.Label} is on the toolbar already.");
            return;
        }
        var count = _editor.Current.Count;
        Announce(at == 0
            ? $"Added {choice.Label} at the start of the toolbar, 1 of {count}."
            : $"Added {choice.Label} after {_editor.Current[at - 1].Title}, {at + 1} of {count}.");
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
        var minHeight = current.Count == 0 ? _emptyHeight : 0;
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
        if (rects.Count == 0) rects.Add(new Rect(0, 0, 160, _emptyHeight));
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

    /// <summary>
    /// Lays the SFTP strip's tiles out in a row, as the bar does (issue #475): the spacer's tile, which stands for
    /// the path box, takes whatever room the others leave, so what comes after it sits on the right. With no spacer
    /// the tiles sit on the left, and the room after them is where the path box goes.
    /// </summary>
    internal sealed class SpacerFillPanel : Panel
    {
        private static bool IsSpacer(Control child) => child.DataContext is ToolbarEntry { IsSpacer: true };

        protected override Size MeasureOverride(Size availableSize)
        {
            double width = 0, height = 0;
            foreach (var child in Children)
            {
                child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
                width += child.DesiredSize.Width;
                height = Math.Max(height, child.DesiredSize.Height);
            }
            return new Size(width, height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var spare = Math.Max(0, finalSize.Width - Children.Sum(c => c.DesiredSize.Width));
            double x = 0;
            foreach (var child in Children)
            {
                var width = child.DesiredSize.Width + (IsSpacer(child) ? spare : 0);
                child.Arrange(new Rect(x, 0, width, finalSize.Height));
                x += width;
            }
            return finalSize;
        }
    }
}
