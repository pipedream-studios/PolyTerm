using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;

namespace PolyTerm.App.Icons;

/// <summary>
/// Shows an icon by its stable ID, from the icon set in use (issue #450). It takes its colour from the
/// inherited foreground, so it follows the theme and a button's disabled state, and redraws when the set
/// changes. An ID no set has shows <see cref="FallbackText"/>.
/// </summary>
public sealed class IconPresenter : Decorator
{
    private const string NoFallback = "?";

    /// <summary>A glyph's font size as a share of <see cref="Size"/>: emoji fill their font size and more.</summary>
    private const double GlyphScale = 0.9;

    /// <summary>Defines <see cref="IconId"/>.</summary>
    public static readonly StyledProperty<string?> IconIdProperty =
        AvaloniaProperty.Register<IconPresenter, string?>(nameof(IconId));

    /// <summary>Defines <see cref="FallbackText"/>.</summary>
    public static readonly StyledProperty<string?> FallbackTextProperty =
        AvaloniaProperty.Register<IconPresenter, string?>(nameof(FallbackText));

    /// <summary>Defines <see cref="Size"/>.</summary>
    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<IconPresenter, double>(nameof(Size), 16);

    /// <summary>Defines <see cref="IsTabIcon"/>.</summary>
    public static readonly StyledProperty<bool> IsTabIconProperty =
        AvaloniaProperty.Register<IconPresenter, bool>(nameof(IsTabIcon));

    /// <summary>Defines <see cref="Foreground"/>.</summary>
    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<IconPresenter>();

    private bool _following;

    /// <summary>The icon's stable ID, such as <c>action.connection.new</c> or <c>protocol.ssh</c>.</summary>
    public string? IconId { get => GetValue(IconIdProperty); set => SetValue(IconIdProperty, value); }

    /// <summary>The glyph to show if no icon set has <see cref="IconId"/>.</summary>
    public string? FallbackText { get => GetValue(FallbackTextProperty); set => SetValue(FallbackTextProperty, value); }

    /// <summary>The icon's width and height. A glyph's font size is scaled from it.</summary>
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    /// <summary>
    /// For a session tab's header: the icon shows only while the set in use has icons on tabs
    /// (<see cref="IconSet.TabIcons"/>). It then controls <see cref="Visual.IsVisible"/>, so don't set that too.
    /// </summary>
    public bool IsTabIcon { get => GetValue(IsTabIconProperty); set => SetValue(IsTabIconProperty, value); }

    /// <summary>The icon's colour, inherited from the control it sits in unless set here.</summary>
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IconLibrary.Changed += OnSetChanged;
        _following = true;
        Rebuild();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The event is static: staying subscribed would keep this control alive for good.
        IconLibrary.Changed -= OnSetChanged;
        _following = false;
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Off screen there's nothing to keep current; attaching rebuilds.
        if (!_following) return;
        if (change.Property == IconIdProperty || change.Property == FallbackTextProperty || change.Property == SizeProperty
            || change.Property == IsTabIconProperty)
            Rebuild();
        else if (change.Property == ForegroundProperty)
            Recolour();
    }

    private void OnSetChanged(object? sender, EventArgs e) => Rebuild();

    private void Rebuild()
    {
        // A set that doesn't have a protocol gets the default set's icon, so whether tabs show one at all
        // goes by the set in use, not by the one the icon comes from.
        if (IsTabIcon) IsVisible = IconLibrary.Current?.TabIcons == true;
        var icon = IconLibrary.Resolve(IconId);
        if (icon is null || icon.Glyph is not null)
        {
            // A TextBlock inherits the foreground by itself, and keeps its natural height.
            Child = new TextBlock
            {
                Text = icon?.Glyph ?? (string.IsNullOrEmpty(FallbackText) ? NoFallback : FallbackText),
                FontSize = Math.Round(Size * GlyphScale),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            return;
        }

        var canvas = new Canvas { Width = icon.ViewBox, Height = icon.ViewBox };
        foreach (var geometry in icon.Paths)
        {
            var path = new Avalonia.Controls.Shapes.Path { Data = geometry, Tag = icon.Style.Mode };
            if (icon.Style.Mode == IconDrawMode.Stroke)
            {
                path.StrokeThickness = icon.Style.StrokeWidth;
                path.StrokeLineCap = icon.Style.LineCap;
                path.StrokeJoin = icon.Style.LineJoin;
            }
            canvas.Children.Add(path);
        }
        Child = new Viewbox { Width = Size, Height = Size, Child = canvas };
        Recolour();
    }

    /// <summary>Gives the paths the current foreground. Shapes don't inherit it as text does.</summary>
    private void Recolour()
    {
        if (Child is not Viewbox { Child: Canvas canvas }) return;
        foreach (var path in canvas.Children.OfType<Shape>())
        {
            if (path.Tag is IconDrawMode.Fill) path.Fill = Foreground;
            else path.Stroke = Foreground;
        }
    }
}
