using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PolyTerm.App.Actions;

namespace PolyTerm.App.Views;

/// <summary>
/// The small window shown while a toolbar is edited by dragging (issues #473 and #475). It has a tile for each action that
/// isn't on the toolbar, and for a separator and the spacer. Drag a tile onto the toolbar to add it, and drag a
/// tile of the toolbar back here to take it off. <b>Done</b> keeps the changes: it closes the window with
/// <see cref="Accepted"/> set. <b>Cancel</b>, and closing the window, leave the toolbar as it was.
/// </summary>
internal sealed class ToolbarPaletteWindow : Window
{
    private static readonly string[] SizeNames = ["Small", "Normal", "Large"];

    private readonly ToolbarEditor _editor;

    /// <summary>True when Done was chosen, false for Cancel or closing the window.</summary>
    public bool Accepted { get; private set; }

    public ToolbarPaletteWindow(ToolbarEditor editor)
    {
        _editor = editor;
        Title = editor.Title;
        // The window opens as big as its controls need (PaletteLayout), and keeps that size once open, so it
        // doesn't jump as tiles come and go while you drag. It can be resized after that.
        SizeToContent = SizeToContent.WidthAndHeight;
        Opened += (_, _) => SizeToContent = SizeToContent.Manual;
        MinWidth = 360;
        MinHeight = 260;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var available = new ItemsControl
        {
            ItemsSource = editor.Available,
            ItemsPanel = new FuncTemplate<Panel?>(() => new WrapPanel()),
            ItemTemplate = new FuncDataTemplate<ToolbarEntry>((entry, _) => ToolbarDrag.CreateTile(entry, null)),
        };
        AutomationProperties.SetName(available, "Actions that aren't on the toolbar");
        var allOn = new TextBlock
        {
            Text = "Every action is on the toolbar.", Opacity = 0.6, TextWrapping = TextWrapping.Wrap,
            IsVisible = editor.Available.Count == 0,
        };
        editor.Available.CollectionChanged += (_, _) => allOn.IsVisible = editor.Available.Count == 0;

        // A toolbar has one spacer (on the SFTP toolbar, one path box), so its tile fades while the toolbar has
        // one, and can't be dragged.
        var spacerTile = ToolbarDrag.CreateTile(editor.SpacerEntry, null, () => editor.CanAddSpacer);
        void ShowSpacerTile() => spacerTile.Opacity = editor.CanAddSpacer ? 1 : 0.35;
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarEditor.CanAddSpacer)) ShowSpacerTile();
        };
        ShowSpacerTile();
        var layoutTiles = new WrapPanel { Children = { ToolbarDrag.CreateTile(ToolbarEditor.SeparatorEntry, null), spacerTile } };

        var done = new Button { Content = "Done", IsDefault = true, MinWidth = 80 };
        done.Click += (_, _) => { Accepted = true; Close(); };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        cancel.Click += (_, _) => Close();
        var reset = new Button { Content = "Reset to _default" };
        ToolTip.SetTip(reset, "Show the built-in buttons and look. Nothing is saved until you choose Done.");
        reset.Click += (_, _) => editor.ResetToDefault();
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0), Children = { done, cancel, reset },
        };

        // How the toolbar looks: the tiles on the toolbar follow these at once.
        var labels = new CheckBox { Content = editor.ShowLabelsText, IsChecked = editor.ShowLabels };
        labels.IsCheckedChanged += (_, _) => editor.ShowLabels = labels.IsChecked == true;
        var size = new ComboBox { ItemsSource = SizeNames, SelectedIndex = (int)editor.IconSize, MinWidth = 110 };
        AutomationProperties.SetName(size, "Icon size");
        size.SelectionChanged += (_, _) =>
        {
            if (size.SelectedIndex >= 0) editor.IconSize = (ToolbarIconSize)size.SelectedIndex;
        };
        // Reset changes the editor, so the boxes follow it.
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarEditor.ShowLabels)) labels.IsChecked = editor.ShowLabels;
            else if (e.PropertyName == nameof(ToolbarEditor.IconSize)) size.SelectedIndex = (int)editor.IconSize;
        };
        var look = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 12, 0, 0),
            Children =
            {
                labels,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    Children = { new TextBlock { Text = "Icon size:", VerticalAlignment = VerticalAlignment.Center }, size },
                },
            },
        };

        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Drag a tile onto the toolbar to add it. Drag the buttons on the toolbar to move them, or drag one back here to take it off. Nothing changes until you choose Done.",
        };
        // Two groups of tiles (decided 2026-12-03): actions, which are buttons that do something, and the layout
        // tiles (a separator, and the spacer or, on the SFTP toolbar, the path box), which arrange them.
        var actionsHeading = new TextBlock { Text = "Actions", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
        var layoutHeading = new TextBlock { Text = "Layout", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

        // The actions' tiles take what height is left, with room for two rows so there is space to drop onto,
        // and the whole window takes drops: a tile of the toolbar dropped anywhere on it comes off the toolbar.
        var tiles = new ScrollViewer
        {
            MinHeight = 110,
            Content = new Panel { Children = { available, allOn } },
        };
        // The look row and the buttons set the width, so the buttons end where the row above them does; the hint
        // and the tiles wrap to it.
        Content = new PaletteLayout(tiles, [look, buttons])
        {
            Margin = new Thickness(16),
            Children = { hint, actionsHeading, tiles, layoutHeading, layoutTiles, look, buttons },
        };

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = ToolbarDrag.Current is { FromPalette: false } ? DragDropEffects.Move : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            if (ToolbarDrag.Current is not { } source) return;
            Drop(source);
            e.Handled = true;
        });
    }

    /// <summary>
    /// Lays the window out top to bottom. While the window sizes to its content, it is as wide as the widest of
    /// <paramref name="sizers"/>, and everything else wraps to that width; once it has a size, everything takes
    /// that width. <paramref name="fill"/> takes the height the others leave (up to a cap while sizing to content,
    /// after which it scrolls).
    /// </summary>
    internal sealed class PaletteLayout(Control fill, IReadOnlyList<Control> sizers) : Panel
    {
        /// <summary>The most the tiles take while the window sizes itself: the rest scrolls.</summary>
        private const double MaxFillHeight = 320;

        protected override Size MeasureOverride(Size availableSize)
        {
            // While sizing to content the window offers up to the screen's width, not an endless one.
            var sizing = TopLevel.GetTopLevel(this) is not Window { SizeToContent: SizeToContent.Manual };
            var width = availableSize.Width;
            if (sizing || double.IsInfinity(width))
            {
                width = 0;
                foreach (var sizer in sizers)
                {
                    sizer.Measure(Size.Infinity);
                    width = Math.Max(width, sizer.DesiredSize.Width);
                }
            }
            double height = 0;
            foreach (var child in Children)
            {
                if (child == fill) continue;
                child.Measure(new Size(width, double.PositiveInfinity));
                height += child.DesiredSize.Height;
            }
            var spare = sizing || double.IsInfinity(availableSize.Height)
                ? MaxFillHeight
                : Math.Max(0, availableSize.Height - height);
            fill.Measure(new Size(width, spare));
            return new Size(width, height + fill.DesiredSize.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var others = Children.Where(c => c != fill).Sum(c => c.DesiredSize.Height);
            double y = 0;
            foreach (var child in Children)
            {
                var height = child == fill ? Math.Max(0, finalSize.Height - others) : child.DesiredSize.Height;
                child.Arrange(new Rect(0, y, finalSize.Width, height));
                y += height;
            }
            return finalSize;
        }
    }

    /// <summary>Does what dropping <paramref name="source"/> on the palette does: a tile of the toolbar comes off it. A tile of the palette stays where it is.</summary>
    internal void Drop(ToolbarDrag.Source source)
    {
        if (!source.FromPalette && source.StripIndex < _editor.Current.Count) _editor.Remove(source.StripIndex);
    }
}
