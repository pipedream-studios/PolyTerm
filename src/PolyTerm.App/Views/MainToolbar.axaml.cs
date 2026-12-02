using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// The main window's toolbar: a button for each action in a <see cref="ToolbarLayout"/> (issue #449). What doesn't
/// fit the window's width moves into a <c>⋯</c> menu (issue #455), see <see cref="OverflowPanel"/>.
/// </summary>
public sealed partial class MainToolbar : UserControl
{
    public MainToolbar()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, OnClick);
    }

    /// <summary>
    /// Shows <paramref name="layout"/>, looking as <paramref name="options"/> say (the default look if null). Each
    /// button then follows its action's state.
    /// </summary>
    public void Show(ToolbarLayout layout, ToolbarOptions? options = null)
    {
        options ??= ToolbarOptions.Default;
        Root.Classes.Set("noLabels", !options.ShowLabels);
        Root.Classes.Set("iconSmall", options.IconSize == ToolbarIconSize.Small);
        Root.Classes.Set("iconLarge", options.IconSize == ToolbarIconSize.Large);
        Items.ItemsSource = new List<object>([.. layout.Left, new OverflowMarker(), new SpacerMarker(), .. layout.Right]);
    }

    // ---- SPIKE #473: editing on the toolbar --------------------------------------------------------------------
    // While editing, the live buttons are hidden and a strip of tiles for the editor's Current list stands in for
    // them. Tiles can't run anything, so there is nothing to click by mistake. Throwaway.
    private ToolbarEditor? _editor;
    private Border? _strip;
    private ItemsControl? _tiles;
    private Border? _marker;
    private Canvas? _groups;
    private List<Rect> _groupRects = [];

    /// <summary>
    /// Draws a dashed outline round each group of tiles: what is before the spacer, and what is after it. With
    /// no spacer there is one group. The spacer is the gap between the two outlines.
    /// </summary>
    private void UpdateGroups()
    {
        if (_editor is null || _tiles is null || _groups is null) return;
        var current = _editor.Current;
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
        if (Span(0, spacer < 0 ? current.Count : spacer) is { } left) rects.Add(left);
        if (spacer >= 0 && Span(spacer + 1, current.Count) is { } right) rects.Add(right);
        if (rects.Count == 0) rects.Add(new Rect(0, 0, 160, 50));
        if (rects.SequenceEqual(_groupRects)) return;

        _groupRects = rects;
        _groups.Children.Clear();
        foreach (var r in rects)
        {
            var box = new Avalonia.Controls.Shapes.Rectangle
            {
                Width = r.Width, Height = r.Height, RadiusX = 4, RadiusY = 4, StrokeThickness = 1,
                Stroke = Avalonia.Media.Brushes.DodgerBlue,
                StrokeDashArray = [4, 3],
            };
            Canvas.SetLeft(box, r.X);
            Canvas.SetTop(box, r.Y);
            _groups.Children.Add(box);
        }
    }

    public void BeginEdit(ToolbarEditor editor)
    {
        _editor = editor;
        if (_strip is null)
        {
            _tiles = new ItemsControl
            {
                ItemsPanel = new Avalonia.Controls.Templates.FuncTemplate<Panel?>(() => new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal }),
                ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<ToolbarEntry>((entry, _) =>
                    ToolbarDrag.CreateTile(entry, tile => tile.GetVisualParent() is Control c ? _tiles!.IndexFromContainer(c) : -1)),
            };
            _groups = new Canvas { IsHitTestVisible = false };
            _marker = new Border
            {
                Width = 3, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, IsHitTestVisible = false, IsVisible = false,
                Background = Avalonia.Media.Brushes.DodgerBlue,
            };
            _strip = new Border
            {
                Margin = new Avalonia.Thickness(4),
                MinHeight = 50,
                Background = Avalonia.Media.Brushes.Transparent,
                Child = new Grid { Children = { _groups, _tiles, _marker } },
            };
            _tiles.LayoutUpdated += (_, _) => UpdateGroups();
            DragDrop.SetAllowDrop(_strip, true);
            _strip.AddHandler(DragDrop.DragOverEvent, Strip_DragOver);
            _strip.AddHandler(DragDrop.DragLeaveEvent, (_, _) => _marker.IsVisible = false);
            _strip.AddHandler(DragDrop.DropEvent, Strip_Drop);
            Root.Children.Add(_strip);
        }
        _tiles!.ItemsSource = editor.Current;
        _strip.IsVisible = true;
        Items.IsVisible = false;
    }

    public void EndEdit()
    {
        _editor = null;
        if (_strip is not null) { _strip.IsVisible = false; _tiles!.ItemsSource = null; }
        Items.IsVisible = true;
    }

    /// <summary>The gap (0 to Count) nearest the pointer, and the x to draw the marker at.</summary>
    private (int Gap, double X) GapAt(Avalonia.Point inStrip)
    {
        var count = _editor!.Current.Count;
        double lastRight = 0;
        for (var i = 0; i < count; i++)
        {
            if (_tiles!.ContainerFromIndex(i) is not { } c) continue;
            var left = c.TranslatePoint(new Avalonia.Point(0, 0), _strip!)?.X ?? 0;
            if (inStrip.X < left + c.Bounds.Width / 2) return (i, left);
            lastRight = left + c.Bounds.Width;
        }
        return (count, lastRight);
    }

    private void Strip_DragOver(object? sender, DragEventArgs e)
    {
        if (_editor is null || ToolbarDrag.Current is not { } src
            || (src.StripIndex < 0 && src.Entry.IsSpacer && !_editor.CanAddSpacer))
        {
            e.DragEffects = DragDropEffects.None;
            _marker!.IsVisible = false;
            return;
        }
        e.DragEffects = DragDropEffects.Move;
        var (_, x) = GapAt(e.GetPosition(_strip!));
        _marker!.Margin = new Avalonia.Thickness(Math.Max(0, x - 1), 0, 0, 0);
        _marker.IsVisible = true;
        e.Handled = true;
    }

    private void Strip_Drop(object? sender, DragEventArgs e)
    {
        _marker!.IsVisible = false;
        if (_editor is null || ToolbarDrag.Current is not { } src) return;
        var (gap, _) = GapAt(e.GetPosition(_strip!));
        if (src.StripIndex >= 0) _editor.MoveToGap(src.StripIndex, gap);
        else if (src.Entry.IsSeparator) _editor.AddSeparatorAt(gap);
        else if (src.Entry.IsSpacer) _editor.AddSpacerAt(gap);
        else _editor.AddAt(src.Entry, gap);
        e.Handled = true;
    }

    private void OnClick(object? sender, RoutedEventArgs e)
    {
        if (e.Source is not Button { DataContext: OverflowMarker } button || Items.ItemsPanelRoot is not OverflowPanel panel) return;
        e.Handled = true;
        BuildMenu(panel.Overflowed).ShowAt(button);
    }

    /// <summary>
    /// A menu with an entry for each overflowed action, built as it opens so it shows the actions' state then. Each
    /// entry runs its action's command and follows whether the action is enabled. Lines that would lead or trail
    /// the menu, or double up, are left out.
    /// </summary>
    internal static MenuFlyout BuildMenu(IEnumerable<object> overflowed)
    {
        var flyout = new MenuFlyout();
        var items = (System.Collections.IList)flyout.Items;
        foreach (var item in overflowed)
        {
            if (item is UiAction { IsVisible: true } action)
            {
                var entry = new MenuItem
                {
                    Header = action.Label,
                    Command = action.Command,
                    Icon = new IconPresenter { IconId = action.IconId, FallbackText = action.Glyph, Size = 16 },
                    ToggleType = action.IsChecked ? MenuItemToggleType.CheckBox : MenuItemToggleType.None,
                    IsChecked = action.IsChecked,
                };
                entry.Bind(IsEnabledProperty, new Binding(nameof(UiAction.IsEnabled)) { Source = action });
                Avalonia.Automation.AutomationProperties.SetAutomationId(entry, $"OverflowItem.{action.Id}");
                ToolTip.SetTip(entry, action.ToolTip);
                items.Add(entry);
            }
            else if (item is ToolbarSeparator { IsVisible: true } && items.Count > 0 && items[items.Count - 1] is not Separator)
                items.Add(new Separator());
        }
        if (items.Count > 0 && items[items.Count - 1] is Separator) items.RemoveAt(items.Count - 1);
        return flyout;
    }
}
