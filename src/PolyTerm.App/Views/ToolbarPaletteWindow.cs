using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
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
    private static readonly string[] SpacingNames = ["Compact", "Normal", "Roomy"];

    /// <summary>What the Alt key is called here: on a Mac it is Option.</summary>
    internal static string AltKeyName => OperatingSystem.IsMacOS() ? "Option (⌥)" : "Alt";

    private readonly ToolbarEditor _editor;
    private readonly ItemsControl _available;
    private readonly WrapPanel _layoutTiles;
    private readonly TextBlock _status;

    /// <summary>True when Done was chosen, false for Cancel or closing the window.</summary>
    public bool Accepted { get; private set; }

    /// <summary>What this window edits.</summary>
    internal ToolbarEditor Editor => _editor;

    /// <summary>What the last key did, on the toolbar or here; empty until a key has done something.</summary>
    internal string Status => _status.Text ?? "";

    /// <summary>Optional picker override for headless tests so parameterised add flows can be tested without a modal dialog.</summary>
    internal Func<string, Task<ActionParameterChoice?>>? PickParameterOverride { get; set; }

    /// <summary>Opens the parameter picker for <paramref name="actionId"/>, returning the chosen value or null if cancelled.</summary>
    internal async Task<ActionParameterChoice?> PickParameterAsync(string actionId)
    {
        if (PickParameterOverride is { } pick) return await pick(actionId);
        if (_editor.GetParameterSpec(actionId) is not { } spec) return null;
        var choices = _editor.GetAvailableChoices(actionId);
        var emptyMessage = choices.Count == 0 && spec.GetChoices().Count > 0
            ? "Every choice is on the toolbar already."
            : spec.EmptyMessage;
        var picker = new ToolbarParameterPickerWindow(spec.PickerTitle, emptyMessage, choices);
        return await picker.ShowDialog<ActionParameterChoice?>(this);
    }

    /// <summary>Says what a key did, in the window and to screen readers.</summary>
    internal void Announce(string text)
    {
        _status.Text = text;
        _status.IsVisible = text.Length > 0;
    }

    /// <summary>The tiles of the actions that aren't on the toolbar, in order.</summary>
    private List<ToolbarTile> ActionTiles() =>
        Enumerable.Range(0, _editor.Available.Count)
            .Select(i => _available.ContainerFromIndex(i) is { } c ? c as ToolbarTile ?? c.GetVisualDescendants().OfType<ToolbarTile>().FirstOrDefault() : null)
            .OfType<ToolbarTile>()
            .ToList();

    private List<ToolbarTile> LayoutTiles() => _layoutTiles.Children.OfType<ToolbarTile>().ToList();

    /// <summary>Tells each tile where it is in its group, for screen readers ("3 of 9").</summary>
    private void NumberTiles()
    {
        foreach (var group in new[] { ActionTiles(), LayoutTiles() })
            for (var i = 0; i < group.Count; i++)
            {
                if (AutomationProperties.GetPositionInSet(group[i]) != i + 1) AutomationProperties.SetPositionInSet(group[i], i + 1);
                if (AutomationProperties.GetSizeOfSet(group[i]) != group.Count) AutomationProperties.SetSizeOfSet(group[i], group.Count);
            }
    }

    /// <summary>The tile that last had keyboard focus here, so F6 from the toolbar comes back to it.</summary>
    private ToolbarTile? _lastTile;

    /// <summary>
    /// Gives keyboard focus back to the tile that last had it, if it is still here; otherwise to the first action's
    /// tile, or the separator's if every action is on the toolbar.
    /// </summary>
    internal void FocusTiles(NavigationMethod how = NavigationMethod.Directional) =>
        Dispatcher.UIThread.Post(() =>
        {
            var tile = _lastTile is { } last && (ActionTiles().Contains(last) || LayoutTiles().Contains(last))
                ? last
                : ActionTiles().FirstOrDefault() ?? LayoutTiles().First();
            tile.FocusAs(how);
        }, DispatcherPriority.Loaded);

    /// <summary>
    /// The keys on a tile (issue #477): the arrow keys go to the tile before or after it in its group, Home and End
    /// to the first and last, Enter or Space puts it on the toolbar after the chosen button, and F6 goes to the toolbar.
    /// </summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not ToolbarTile tile || e.KeyModifiers != KeyModifiers.None) return;
        var group = LayoutTiles().Contains(tile) ? LayoutTiles() : ActionTiles();
        var index = group.IndexOf(tile);
        switch (e.Key)
        {
            case Key.Left or Key.Up when index > 0:
                group[index - 1].Focus(NavigationMethod.Directional);
                break;
            case Key.Right or Key.Down when index < group.Count - 1:
                group[index + 1].Focus(NavigationMethod.Directional);
                break;
            case Key.Left or Key.Up or Key.Right or Key.Down:
                break;
            case Key.Home:
                group[0].Focus(NavigationMethod.Directional);
                break;
            case Key.End:
                group[^1].Focus(NavigationMethod.Directional);
                break;
            case Key.Enter or Key.Space:
                AddWithKeys(tile.Entry, index);
                break;
            case Key.F6:
                FocusToolbar();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Puts <paramref name="entry"/> on the toolbar after the chosen button, says so, and keeps the keys on the tile that takes its place here.</summary>
    private void AddWithKeys(ToolbarEntry entry, int index)
    {
        if (entry.IsParameterisedTemplate)
        {
            _ = AddParameterisedWithKeysAsync(entry, index);
            return;
        }
        var at = _editor.AddAfterChosen(entry);
        if (at < 0)
        {
            Announce(entry.IsSpacer ? $"The toolbar has a {entry.Title.ToLowerInvariant()} already." : $"{entry.Title} is on the toolbar already.");
            return;
        }
        var count = _editor.Current.Count;
        Announce(at == 0
            ? $"Added {entry.Title} at the start of the toolbar, 1 of {count}."
            : $"Added {entry.Title} after {_editor.Current[at - 1].Title}, {at + 1} of {count}.");
        if (entry.IsSeparator || entry.IsSpacer) return;
        // The action's tile has gone from here: the keys go to the one that took its place.
        Dispatcher.UIThread.Post(() =>
        {
            var tiles = ActionTiles();
            (tiles.Count > 0 ? tiles[Math.Min(index, tiles.Count - 1)] : LayoutTiles().First()).Focus(NavigationMethod.Directional);
        }, DispatcherPriority.Loaded);
    }

    private async Task AddParameterisedWithKeysAsync(ToolbarEntry entry, int index)
    {
        try
        {
            var choice = await PickParameterAsync(entry.Id);
            if (choice is null) return;
            var at = _editor.AddParameterisedAfterChosen(entry.Id, choice);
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
        finally
        {
            // Restore keyboard focus to the tile in the palette (on Linux and macOS closing the modal picker
            // leaves focus unset so the next Enter would activate Done).
            Dispatcher.UIThread.Post(() =>
            {
                var tiles = ActionTiles();
                var target = tiles.FirstOrDefault(t => t.Entry.Id == entry.Id)
                    ?? (tiles.Count > 0 ? tiles[Math.Min(index, tiles.Count - 1)] : LayoutTiles().First());
                target.FocusAs(NavigationMethod.Directional);
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>Gives keyboard focus to the chosen button on the toolbar being edited, in the window that owns this one.</summary>
    private void FocusToolbar()
    {
        if (Owner is not Window owner || owner.GetVisualDescendants().OfType<ToolbarEditStrip>().FirstOrDefault(s => s.Editor == _editor) is not { } strip)
            return;
        if (!strip.FocusChosen(activating: true))
        {
            Announce("The toolbar is empty. Enter adds the tile you're on.");
            return;
        }
        owner.Activate();
    }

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

        var available = _available = new ItemsControl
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
        var layoutTiles = _layoutTiles = new WrapPanel { Children = { ToolbarDrag.CreateTile(ToolbarEditor.SeparatorEntry, null), spacerTile } };
        AutomationProperties.SetName(layoutTiles, "Layout");

        // Each group of tiles is a list that Tab reaches once, at the tile last chosen in it; the arrow keys go
        // between its tiles (issue #477).
        foreach (var group in new Control[] { available, layoutTiles })
        {
            AutomationProperties.SetControlTypeOverride(group, Avalonia.Automation.Peers.AutomationControlType.List);
            KeyboardNavigation.SetTabNavigation(group, KeyboardNavigationMode.Once);
            group.LayoutUpdated += (_, _) => NumberTiles();
        }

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
        // The room round and between the buttons (issue #478).
        var spacing = new ComboBox { ItemsSource = SpacingNames, SelectedIndex = (int)editor.Spacing, MinWidth = 110 };
        AutomationProperties.SetName(spacing, "Spacing");
        spacing.SelectionChanged += (_, _) =>
        {
            if (spacing.SelectedIndex >= 0) editor.Spacing = (ToolbarSpacing)spacing.SelectedIndex;
        };
        // Reset changes the editor, so the boxes follow it.
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ToolbarEditor.ShowLabels)) labels.IsChecked = editor.ShowLabels;
            else if (e.PropertyName == nameof(ToolbarEditor.IconSize)) size.SelectedIndex = (int)editor.IconSize;
            else if (e.PropertyName == nameof(ToolbarEditor.Spacing)) spacing.SelectedIndex = (int)editor.Spacing;
        };
        static StackPanel Labelled(string text, Control box) => new()
        {
            Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }, box },
        };
        var look = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 16, Margin = new Thickness(0, 12, 0, 0),
            Children = { labels, Labelled("Icon size:", size), Labelled("Spacing:", spacing) },
        };

        var hint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Drag a tile onto the toolbar to add it. Drag the buttons on the toolbar to move them, or drag one back here to take it off. Nothing changes until you choose Done.\n\n" +
                   $"With the keys: Enter adds the tile you're on. F6 goes to the toolbar and back; there, {AltKeyName} with an arrow moves a button and Delete takes it off.",
        };
        // What the last key did, which screen readers read out as it changes.
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.75, Margin = new Thickness(0, 8, 0, 0), IsVisible = false };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        // Two groups of tiles (decided 2026-12-03): actions, which are buttons that do something, and the layout
        // tiles (a separator, and the spacer or, on the SFTP toolbar, the path box), which arrange them.
        var actionsHeading = new TextBlock { Text = "Actions", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 4) };
        var layoutHeading = new TextBlock { Text = "Layout", FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 10, 0, 4) };

        // The actions' tiles take what height is left, with room for two rows so there is space to drop onto,
        // and the whole window takes drops: a tile of the toolbar dropped anywhere on it comes off the toolbar.
        var tiles = new ScrollViewer
        {
            Content = new Panel { Children = { available, allOn } },
        };
        // The look row and the buttons set the width, so the buttons end where the row above them does; the hint
        // and the tiles wrap to it.
        Content = new PaletteLayout(tiles, [look, buttons])
        {
            Margin = new Thickness(16),
            Children = { hint, actionsHeading, tiles, layoutHeading, layoutTiles, _status, look, buttons },
        };

        // On the content, not the window: Done is the default button, and takes Enter as it reaches the window.
        ((Control)Content).AddHandler(KeyDownEvent, OnKeyDown);
        AddHandler(GotFocusEvent, (_, e) => { if (e.Source is ToolbarTile tile) _lastTile = tile; });
        // The keys start on the first tile, so a screen reader is somewhere useful as the window opens.
        Opened += (_, _) => FocusTiles(NavigationMethod.Unspecified);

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

        /// <summary>
        /// The least the tiles take while the window sizes itself: two rows, so there is space to drop onto. Only
        /// then: once the window has its size, the status line showing (or the window made smaller) shrinks the
        /// tiles, which scroll. A MinHeight on the tiles themselves would make them overflow their slot, and
        /// Avalonia centres an overflowing control, over the heading above it (issue #477).
        /// </summary>
        internal const double MinFillHeight = 110;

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
            var fillHeight = sizing ? Math.Max(MinFillHeight, fill.DesiredSize.Height) : fill.DesiredSize.Height;
            return new Size(width, height + fillHeight);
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
