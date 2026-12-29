using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Views;

/// <summary>
/// A tile, on the toolbar being edited or in the palette (issue #477): it can take keyboard focus, screen readers
/// see it as an item of a list named after its action, and it draws a ring round itself while it has keyboard
/// focus or is the toolbar's <see cref="ToolbarEditor.Chosen"/> item (<see cref="IsChosen"/>).
/// </summary>
internal sealed class ToolbarTile : Border
{
    public static readonly StyledProperty<bool> IsChosenProperty = AvaloniaProperty.Register<ToolbarTile, bool>(nameof(IsChosen));

    private bool _focusVisible;

    /// <summary>
    /// The ring, over the content and out to the tile's border, so it takes no room and is clipped with the tile.
    /// (It isn't an adorner: the window's adorner layer isn't clipped, so when the palette's tiles scroll, an
    /// adorner ring was drawn over the heading above them.)
    /// </summary>
    private readonly Border _ring = new()
    {
        BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(4), IsHitTestVisible = false, IsVisible = false,
    };

    private readonly Panel _host = new();
    private Control? _content;

    public ToolbarTile(ToolbarEntry entry)
    {
        Entry = entry;
        Focusable = true;
        _ring.Bind(BorderBrushProperty, _ring.GetResourceObservable("SystemControlHighlightAccentBrush"));
        _host.Children.Add(_ring);
        Child = _host;
    }

    /// <summary>What the tile stands for.</summary>
    public ToolbarEntry Entry { get; }

    /// <summary>What the tile shows: use this, not <see cref="Decorator.Child"/>, which holds it and the ring.</summary>
    public Control? Content
    {
        get => _content;
        set
        {
            if (_content is not null) _host.Children.Remove(_content);
            _content = value;
            if (value is not null) _host.Children.Insert(0, value);
        }
    }

    /// <summary>Whether the tile is the one the keys on the toolbar act on, and what the palette adds after.</summary>
    public bool IsChosen
    {
        get => GetValue(IsChosenProperty);
        set => SetValue(IsChosenProperty, value);
    }

    /// <summary>Whether the ring shows: the tile has focus from the keyboard, or is chosen.</summary>
    internal bool ShowsRing => _focusVisible || IsChosen;

    /// <summary>
    /// Gives the tile focus as <paramref name="how"/> says. If it has focus already, which happens when its window
    /// gave it back as it activated, focusing it again changes nothing, so the ring follows <paramref name="how"/> here.
    /// </summary>
    internal void FocusAs(NavigationMethod how)
    {
        if (!IsFocused)
        {
            Focus(how);
            return;
        }
        _focusVisible = how is NavigationMethod.Tab or NavigationMethod.Directional;
        UpdateRing();
    }

    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        // A click focuses the tile too, but only the keyboard shows where focus is, as buttons do.
        _focusVisible = e.NavigationMethod is NavigationMethod.Tab or NavigationMethod.Directional;
        UpdateRing();
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _focusVisible = false;
        UpdateRing();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _focusVisible = false;
        UpdateRing();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsChosenProperty) UpdateRing();
        // The ring reaches out over the padding, to just inside the border, whatever the padding is now.
        else if (change.Property == PaddingProperty)
            _ring.Margin = new Thickness(-Padding.Left, -Padding.Top, -Padding.Right, -Padding.Bottom);
    }

    private void UpdateRing() => _ring.IsVisible = ShowsRing;

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    /// <summary>A list item, so a screen reader reads its name and its place ("3 of 9", from the position set on it).</summary>
    private sealed class Peer(ToolbarTile owner) : ControlAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;
    }
}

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
    /// <param name="look">
    /// On the toolbar, the editor whose labels and icon size the tile follows, as the live buttons do
    /// (<see cref="ToolbarOptions"/>). For the SFTP toolbar the tile looks like that toolbar's buttons
    /// (<see cref="SftpTile"/>).
    /// </param>
    internal static ToolbarTile CreateTile(ToolbarEntry entry, Func<Control, int>? indexOf, Func<bool>? canDrag = null, ToolbarEditor? look = null)
    {
        var tile = indexOf is not null && look is { IsSftp: true } ? SftpTile(entry, look) : RibbonTile(entry, indexOf is not null, look);
        MakeDraggable(tile, entry, indexOf, canDrag);
        return tile;
    }

    /// <summary>A tile for the palette, or for the main toolbar, whose buttons have the icon over the label.</summary>
    private static ToolbarTile RibbonTile(ToolbarEntry entry, bool onToolbar, ToolbarEditor? look)
    {
        var icon = new IconPresenter { IconId = entry.IconId, FallbackText = entry.Glyph, Size = 22, HorizontalAlignment = HorizontalAlignment.Center };
        var label = new TextBlock { Text = entry.Title, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
        if (entry.IsUnavailable)
        {
            icon.Opacity = 0.4;
            label.Opacity = 0.55;
        }
        var tile = new ToolbarTile(entry)
        {
            Padding = new Thickness(9, 5),
            MinWidth = 64,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { icon, label } },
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
            // The same sizes and room the live toolbar has (ToolbarMetrics), and no label also drops the minimum width.
            Follow(tile, look, () =>
            {
                var size = look.IconSize switch { ToolbarIconSize.Small => 16, ToolbarIconSize.Large => 30, _ => 22 };
                if (spacerMark is not null)
                {
                    spacerMark.FontSize = size * 0.8;
                    return;
                }
                icon.Size = size;
                label.IsVisible = look.ShowLabels;
                label.Margin = new Thickness(0, look.IconSize == ToolbarIconSize.Small ? 1 : 2, 0, 0);
                tile.Padding = ToolbarMetrics.RibbonPadding(look.Options);
                tile.MinWidth = ToolbarMetrics.RibbonMinWidth(look.Options);
            });
        }
        if (onToolbar && entry.IsSeparator)
        {
            var line = new Border { Width = 1, Margin = new Thickness(0, 6), HorizontalAlignment = HorizontalAlignment.Center };
            line.Bind(Border.BackgroundProperty, line.GetResourceObservable("SystemControlBackgroundBaseMediumBrush"));
            tile.Padding = default;
            tile.MinWidth = 0;
            tile.Width = ToolbarMetrics.SeparatorTileWidth(ToolbarMetrics.RibbonSeparatorGap(ToolbarSpacing.Normal));
            tile.Content = line;
            if (look is not null)
                Follow(tile, look, () => tile.Width = ToolbarMetrics.SeparatorTileWidth(ToolbarMetrics.RibbonSeparatorGap(look.Spacing)));
        }
        else if (onToolbar && entry.IsSpacer)
        {
            tile.MinWidth = 0;
            tile.Width = 44;
            tile.Content = spacerMark;
        }
        return tile;
    }

    /// <summary>
    /// A tile on the SFTP toolbar (issue #475): the size of its buttons, with the icon beside the label, and the
    /// icon or the text left out as the action's own <see cref="CompactButton"/> says (<see cref="SftpToolbarButton.Look"/>).
    /// The spacer is where the path box goes, so its tile looks like the box, and the strip stretches it to fill the
    /// room the buttons leave.
    /// </summary>
    internal static ToolbarTile SftpTile(ToolbarEntry entry, ToolbarEditor look)
    {
        var tile = new ToolbarTile(entry)
        {
            Height = SftpHeight,
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            BorderBrush = Brushes.Transparent,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        if (entry.IsSeparator)
        {
            // Two points wider than the live line and the room either side of it, to be easier to pick up.
            var line = new Border { Width = 1, Margin = new Thickness(0, 3), HorizontalAlignment = HorizontalAlignment.Center };
            line.Bind(Border.BackgroundProperty, line.GetResourceObservable("SystemControlBackgroundBaseMediumBrush"));
            tile.Content = line;
            Follow(tile, look, () => tile.Width = ToolbarMetrics.SeparatorTileWidth(ToolbarMetrics.SftpSeparatorGap(look.Spacing)));
            return tile;
        }
        if (entry.IsSpacer)
        {
            tile.MinWidth = SftpPathBoxMinWidth;
            tile.Margin = new Thickness(2, 0);
            tile.Bind(Border.BorderBrushProperty, tile.GetResourceObservable("SystemControlForegroundBaseMediumLowBrush"));
            tile.Content = new TextBlock
            {
                Text = $"{entry.Glyph}  {entry.Title}", Opacity = 0.6, FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0),
            };
            return tile;
        }

        var icon = new IconPresenter { IconId = entry.IconId, FallbackText = entry.Glyph, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock { Text = entry.Title, VerticalAlignment = VerticalAlignment.Center };
        if (entry.IsUnavailable)
        {
            icon.Opacity = 0.4;
            label.Opacity = 0.55;
        }
        tile.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, Children = { icon, label },
        };
        Follow(tile, look, () =>
        {
            var (showIcon, showText, size) = SftpToolbarButton.Look(entry.Compact, look.Options);
            icon.IsVisible = showIcon;
            icon.Size = size;
            label.IsVisible = showText;
            // Half the gap each side of every tile makes the whole gap between two of them, as between the buttons.
            tile.Padding = ToolbarMetrics.SftpPadding(look.Spacing);
            tile.MinWidth = ToolbarMetrics.SftpMinWidth(look.Spacing);
            tile.Margin = new Thickness(ToolbarMetrics.SftpGap(look.Spacing) / 2, 0);
        });
        return tile;
    }

    /// <summary>How tall the SFTP toolbar's buttons are (<c>SftpBrowserView.axaml</c>), and so its tiles.</summary>
    internal const double SftpHeight = 28;

    /// <summary>The least room the path box's tile takes, so there is always something to see and to drop beside.</summary>
    internal const double SftpPathBoxMinWidth = 120;

    /// <summary>
    /// Runs <paramref name="apply"/> now, and again whenever the editor's look (labels, icon size or spacing) changes
    /// while the tile is on screen, so the tiles look like the buttons would.
    /// </summary>
    private static void Follow(ToolbarTile tile, ToolbarEditor look, Action apply)
    {
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(ToolbarEditor.ShowLabels) or nameof(ToolbarEditor.IconSize) or nameof(ToolbarEditor.Spacing)) apply();
        }
        apply();
        tile.AttachedToVisualTree += (_, _) => { look.PropertyChanged += OnChanged; apply(); };
        tile.DetachedFromVisualTree += (_, _) => look.PropertyChanged -= OnChanged;
    }

    /// <summary>What every tile does, wherever it is: its name and tooltip, a hover colour, and a drag when the pointer moves with the button down.</summary>
    private static void MakeDraggable(ToolbarTile tile, ToolbarEntry entry, Func<Control, int>? indexOf, Func<bool>? canDrag)
    {
        AutomationProperties.SetAutomationId(tile, entry.Parameter is null ? $"ToolbarTile.{entry.Id}" : $"ToolbarTile.{entry.Id}.{entry.Parameter}");
        AutomationProperties.SetName(tile, entry.Title);
        AutomationProperties.SetHelpText(tile, entry.Detail);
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
            // The tile's content fades while it is dragged, not the tile: the palette fades the spacer's tile
            // itself while the toolbar has one, and a drop that adds the spacer does that before the drag ends.
            var faded = tile.Content ?? tile;
            var opacity = faded.Opacity;
            faded.Opacity = opacity * 0.4;
            try { await DragDrop.DoDragDropAsync(args, transfer, DragDropEffects.Move); }
            finally { faded.Opacity = opacity; Current = null; }
        };
    }
}
