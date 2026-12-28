using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>
/// Dragging tabs along the strip, and into and out of tab groups (issue #727). A tab dropped on a tab of a group joins
/// that group, and one dropped anywhere else leaves its group. Dragging a group's name moves the whole group. A line
/// shows where the drop would go, in the colour of the group it would join. Escape, or a drop off the strip, changes nothing.
/// </summary>
/// <remarks>
/// It captures the pointer rather than starting a system drag, as nothing can be dropped outside the strip. Nothing
/// moves before the drop: moving the active tab builds its terminal control again.
/// </remarks>
internal sealed class TabDrag
{
    /// <summary>How far the pointer moves with the button down before it is a drag, not a click.</summary>
    internal const double Threshold = 6;

    /// <summary>How far off the strip the pointer may stray.</summary>
    private const double Slack = 12;

    private readonly TabControl _strip;
    private readonly DropLine _line = new() { IsHitTestVisible = false };

    private SessionTabViewModel? _tab;
    private bool _wholeGroup;
    private Point _pressedAt;
    private bool _dragging;
    private List<Control> _faded = [];
    private TopLevel? _window;

    private TabDrag(TabControl strip) => _strip = strip;

    public static void AddTo(TabControl strip)
    {
        var drag = new TabDrag(strip);
        strip.AddHandler(InputElement.PointerPressedEvent, drag.OnPressed, RoutingStrategies.Bubble, handledEventsToo: true);
        strip.AddHandler(InputElement.PointerMovedEvent, drag.OnMoved, RoutingStrategies.Bubble, handledEventsToo: true);
        strip.AddHandler(InputElement.PointerReleasedEvent, drag.OnReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        strip.PointerCaptureLost += (_, _) => drag.Stop();
        strip.DetachedFromVisualTree += (_, _) => drag.Stop();
    }

    private TabGroups? Groups => (_strip.DataContext as MainViewModel)?.Groups;

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        Stop();
        // The tabs' content is inside the TabControl too, but not inside a TabItem.
        if (e.ClickCount != 1 || !e.GetCurrentPoint(_strip).Properties.IsLeftButtonPressed || e.Source is not Visual source
            || source.FindAncestorOfType<Button>(includeSelf: true) is not null
            || source.FindAncestorOfType<TabItem>(includeSelf: true) is not { DataContext: SessionTabViewModel tab }) return;
        _tab        = tab;
        _wholeGroup = source.FindAncestorOfType<TabGroupChip>(includeSelf: true) is not null;
        _pressedAt  = e.GetPosition(_strip);
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_tab is null) return;
        // The release went elsewhere, such as to a dialog that opened meanwhile.
        if (!e.GetCurrentPoint(_strip).Properties.IsLeftButtonPressed) { Stop(); return; }

        if (!_dragging)
        {
            var moved = e.GetPosition(_strip) - _pressedAt;
            if (Math.Abs(moved.X) < Threshold && Math.Abs(moved.Y) < Threshold) return;
            Start(e.Pointer);
        }
        e.Handled = true;
        if (Panel is { } panel) _line.Show(panel, Find(panel, e.GetPosition(panel)));
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        var (tab, wholeGroup, dragging) = (_tab, _wholeGroup, _dragging);
        var place = dragging && Panel is { } panel ? Find(panel, e.GetPosition(panel)) : null;
        Stop();
        if (!dragging) return;
        e.Handled = true;
        if (tab is null || place is null) return;
        if (!wholeGroup) Groups?.MoveTab(tab, place.Gap, place.Group);
        else if (tab.Group is { } group) Groups?.MoveGroup(group, place.Gap);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        Stop();
    }

    private void Start(IPointer pointer)
    {
        _dragging = true;
        pointer.Capture(_strip);
        _window = TopLevel.GetTopLevel(_strip);
        _window?.AddHandler(InputElement.KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        var moving = _wholeGroup && _tab?.Group is { } group ? Groups?.TabsIn(group) ?? [] : [_tab!];
        _faded = [.. moving.Select(t => _strip.ContainerFromItem(t)).OfType<Control>()];
        foreach (var tab in _faded) tab.Opacity = 0.5;
    }

    private void Stop()
    {
        _tab = null;
        if (!_dragging) return;
        _dragging = false;
        _window?.RemoveHandler(InputElement.KeyDownEvent, OnKeyDown);
        _window = null;
        foreach (var tab in _faded) tab.ClearValue(Visual.OpacityProperty);
        _faded = [];
        _line.Hide();
    }

    private TabStripPanel? Panel => _strip.GetVisualDescendants().OfType<TabStripPanel>().FirstOrDefault();

    /// <summary>A place to drop.</summary>
    /// <param name="Gap">Before the tab with this index.</param>
    /// <param name="Group">The group a tab dropped here is in.</param>
    /// <param name="Line">Where the line showing it goes: its middle's X, and the row's top and bottom.</param>
    internal sealed record Place(int Gap, TabGroup? Group, Rect Line);

    /// <summary>Where a drop at <paramref name="at"/> goes, or null if it would change nothing.</summary>
    private Place? Find(TabStripPanel panel, Point at)
    {
        if (Groups is not { } groups || _strip.DataContext is not MainViewModel { Tabs: var tabs } || _tab is null) return null;
        var index = tabs.IndexOf(_tab);
        if (index < 0) return null;
        var headers = Enumerable.Range(0, tabs.Count).Select(i => _strip.ContainerFromIndex(i)?.Bounds ?? default).ToList();
        if (Hit(headers, Math.Max(panel.Bounds.Width, _strip.Bounds.Width), at) is not { } hit) return null;

        if (_wholeGroup)
        {
            if (_tab.Group is not { } moving) return null;
            var first = tabs.IndexOf(groups.TabsIn(moving)[0]);
            var gap = groups.GapForGroup(moving, hit.Gap);
            if (gap >= first && gap <= first + groups.TabsIn(moving).Count) return null;
            return new Place(gap, moving, LineAt(headers, gap == hit.Gap ? hit : new(gap, null, Math.Min(gap, tabs.Count - 1))));
        }

        if (hit.Tab == index) return null;
        var group = groups.GroupAt(_tab, hit.Gap, hit.Tab is { } on ? tabs[on].Group : null);
        if (group == _tab.Group && (hit.Gap == index || hit.Gap == index + 1)) return null;
        return new Place(hit.Gap, group, LineAt(headers, hit));
    }

    /// <summary>What the pointer is on.</summary>
    /// <param name="Gap">The nearest place between two tabs, as the index of the tab after it.</param>
    /// <param name="Tab">The tab it is on, or null if it is next to a row of them.</param>
    /// <param name="Beside">The tab in the pointer's row that the line goes beside.</param>
    internal readonly record struct Target(int Gap, int? Tab, int Beside);

    /// <summary>Finds what a point is on, in a strip that may have several rows, or null if it is off the strip.</summary>
    internal static Target? Hit(IReadOnlyList<Rect> headers, double width, Point at)
    {
        if (headers.Count == 0 || at.X < -Slack || at.X > width + Slack
            || at.Y < headers[0].Top - Slack || at.Y > headers[^1].Bottom + Slack) return null;

        // The last row that starts above the point, or the first row.
        var top = headers.Select(h => h.Top).Where(t => t <= at.Y).DefaultIfEmpty(headers[0].Top).Max();
        var last = -1;
        for (var i = 0; i < headers.Count; i++)
        {
            if (headers[i].Top != top) continue;
            if (at.X < headers[i].Right)
                return at.X < headers[i].Left ? new Target(i, null, i) : new Target(at.X < headers[i].Center.X ? i : i + 1, i, i);
            last = i;
        }
        return new Target(last + 1, null, last);
    }

    private static Rect LineAt(IReadOnlyList<Rect> headers, Target target)
    {
        var beside = headers[target.Beside];
        return new Rect(target.Gap > target.Beside ? beside.Right : beside.Left, beside.Top, 0, beside.Height);
    }

    /// <summary>The line, drawn over the strip.</summary>
    internal sealed class DropLine : Control
    {
        private const double Thickness = 3;
        private Place? _place;
        private IBrush? _brush;

        public void Show(TabStripPanel strip, Place? place)
        {
            if (Parent is null && AdornerLayer.GetAdornerLayer(strip) is { } layer)
            {
                AdornerLayer.SetAdornedElement(this, strip);
                // At either end of a row, half of the line is outside the strip.
                AdornerLayer.SetIsClipEnabled(this, false);
                layer.Children.Add(this);
            }
            _place = place;
            _brush = place is null ? null : Brush(strip, place.Group?.ColorKey) ?? Brush(strip, "SystemControlHighlightAccentBrush");
            IsVisible = place is not null;
            InvalidateVisual();
        }

        public void Hide()
        {
            _place = null;
            (Parent as AdornerLayer)?.Children.Remove(this);
        }

        private static IBrush? Brush(Control from, string? key) =>
            key is not null && from.TryFindResource(key, from.ActualThemeVariant, out var found) ? found as IBrush : null;

        public override void Render(DrawingContext context)
        {
            if (_place is { Line: var line } && _brush is not null)
                context.FillRectangle(_brush, new Rect(line.X - Thickness / 2, line.Y, Thickness, line.Height), 1.5f);
        }
    }
}
