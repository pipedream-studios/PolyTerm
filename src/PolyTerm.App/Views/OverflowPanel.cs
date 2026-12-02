using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>Stands for the <c>⋯</c> button among a toolbar's items (issue #455). The <see cref="OverflowPanel"/> shows it only while something doesn't fit.</summary>
public sealed class OverflowMarker;

/// <summary>Stands for the point where the right-aligned group starts among a toolbar's items. It takes no room.</summary>
public sealed class SpacerMarker;

/// <summary>
/// The items panel of a toolbar that can run out of room (issue #455). Its items are, in order: the left-aligned
/// group, an <see cref="OverflowMarker"/>, a <see cref="SpacerMarker"/>, the right-aligned group. It lays them out
/// in a row, the right group against the right edge. When they don't all fit:
/// <list type="bullet">
/// <item>left-aligned items drop off from the end, so the first ones stay, and the <c>⋯</c> button takes the place
/// after the last one that is left;</item>
/// <item>right-aligned items go only once the left group is empty, from the end.</item>
/// </list>
/// An item that has dropped off is hidden, not removed, so it keeps its bindings and its state. <see cref="Overflowed"/>
/// lists them, for the menu behind the <c>⋯</c> button.
/// </summary>
public sealed class OverflowPanel : Panel
{
    // Hidden controls don't measure, so a width is kept for every child from when it last did.
    private readonly Dictionary<Control, double> _widths = [];

    // Children this panel has hidden. A child that is invisible for any other reason isn't in here.
    private readonly HashSet<Control> _hidden = [];

    private IReadOnlyList<object> _overflowed = [];

    /// <summary>The items that don't fit right now, in toolbar order (not the markers).</summary>
    public IReadOnlyList<object> Overflowed => _overflowed;

    /// <summary>Raised when <see cref="Overflowed"/> changes.</summary>
    public event EventHandler? OverflowChanged;

    private static object? ItemOf(Control child) => child is ContentPresenter { Content: { } content } ? content : child.DataContext;

    private double WidthOf(Control child) => _widths.GetValueOrDefault(child);

    protected override Size MeasureOverride(Size availableSize)
    {
        double height = 0, total = 0;
        foreach (var child in Children)
        {
            if (!_hidden.Contains(child))
            {
                child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
                _widths[child] = child.DesiredSize.Width;
                height = Math.Max(height, child.DesiredSize.Height);
            }
            total += WidthOf(child);
        }

        var width = double.IsInfinity(availableSize.Width) ? total : availableSize.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Plan(finalSize.Width);

        var overflowed = new List<object>();
        double x = 0;
        var rightX = finalSize.Width - RightWidth(shown);
        var children = Children;
        var spacer = IndexOf<SpacerMarker>();
        for (var i = 0; i < children.Count; i++)
        {
            var child = (Control)children[i];
            if (!shown[i])
            {
                Hide(child);
                if (ItemOf(child) is { } item and not OverflowMarker and not SpacerMarker) overflowed.Add(item);
                continue;
            }

            Reveal(child);
            if (i > spacer && spacer >= 0 && x < rightX) x = rightX;
            var width = WidthOf(child);
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width;
        }

        if (!overflowed.SequenceEqual(_overflowed))
        {
            _overflowed = overflowed;
            OverflowChanged?.Invoke(this, EventArgs.Empty);
        }
        return finalSize;
    }

    /// <summary>For each child, whether it has room.</summary>
    private bool[] Plan(double width)
    {
        var children = Children;
        var shown = new bool[children.Count];
        var overflow = IndexOf<OverflowMarker>();
        var spacer = IndexOf<SpacerMarker>();
        if (spacer < 0) spacer = children.Count;

        var left = Enumerable.Range(0, spacer).Where(i => i != overflow).ToList();
        var right = Enumerable.Range(spacer + 1, Math.Max(0, children.Count - spacer - 1)).ToList();

        double Sum(IEnumerable<int> indexes) => indexes.Sum(i => WidthOf((Control)children[i]));

        if (Sum(left) + Sum(right) <= width || double.IsInfinity(width))
        {
            foreach (var i in left.Concat(right)) shown[i] = true;
            if (spacer < children.Count) shown[spacer] = true;
            return shown;
        }

        // Something is going to the menu, so the button needs its room.
        var budget = width - (overflow >= 0 ? WidthOf((Control)children[overflow]) : 0);
        // The left group goes first: the right one loses items only if it doesn't fit even with the left group gone.
        while (right.Count > 0 && Sum(right) > budget)
            right.RemoveAt(right.Count - 1);

        var keep = 0;
        var used = Sum(right);
        foreach (var i in left)
        {
            used += WidthOf((Control)children[i]);
            if (used > budget) break;
            keep++;
        }

        // A line left hanging at the end of what is shown would point at nothing.
        while (keep > 0 && ItemOf((Control)children[left[keep - 1]]) is ToolbarSeparator) keep--;

        foreach (var i in left.Take(keep)) shown[i] = true;
        foreach (var i in right) shown[i] = true;
        if (overflow >= 0) shown[overflow] = true;
        if (spacer < children.Count) shown[spacer] = true;
        return shown;
    }

    private double RightWidth(bool[] shown)
    {
        var spacer = IndexOf<SpacerMarker>();
        if (spacer < 0) return 0;
        double sum = 0;
        for (var i = spacer + 1; i < Children.Count; i++)
            if (shown[i]) sum += WidthOf((Control)Children[i]);
        return sum;
    }

    private int IndexOf<T>()
    {
        for (var i = 0; i < Children.Count; i++)
            if (ItemOf((Control)Children[i]) is T) return i;
        return -1;
    }

    private void Hide(Control child)
    {
        if (!_hidden.Add(child)) return;
        child.IsVisible = false;
    }

    private void Reveal(Control child)
    {
        if (!_hidden.Remove(child)) return;
        child.IsVisible = true;
    }
}
