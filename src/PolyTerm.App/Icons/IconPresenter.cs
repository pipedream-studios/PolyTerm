using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons.Svg;
using LayoutSize = Avalonia.Size;

namespace PolyTerm.App.Icons;

/// <summary>
/// Shows an icon by its stable ID, from the icon set in use (issue #450). It takes its colour from the
/// inherited foreground, so it follows the theme and a button's disabled state, and redraws when the set
/// changes. A theme may give an icon a colour of its own (issue #452), which then replaces the foreground,
/// including one set on this control. An ID no set has shows <see cref="FallbackText"/>.
/// </summary>
public sealed class IconPresenter : Decorator
{
    private const string NoFallback = "?";
    private const string OwnColourPrefix = "PolyTerm.IconColor.";

    /// <summary>How faded an icon with a colour of its own is while disabled, as on the toolbar.</summary>
    private const double DisabledOpacity = 0.35;

    /// <summary>A glyph's font size as a share of <see cref="Size"/>: emoji fill their font size and more.</summary>
    private const double GlyphScale = 0.9;

    /// <summary>
    /// The fonts a glyph is drawn in: the app's own (Inter, as Fluent and <c>WithInterFont</c> set it), then the
    /// platform's colour emoji font, then the system's default. Without the emoji font named, Avalonia draws a
    /// character Inter lacks from a font it has already loaded for other text, if that font has it. On Windows the
    /// toolbar's ⋯ loads Segoe UI Symbol, which has black-and-white emoji, so a run that started on a theme
    /// without glyph icons drew them as silhouettes once it switched to one (issue #514). Inter stays first so
    /// that a glyph's line height, and with it where the icon sits, doesn't change.
    /// </summary>
    internal static readonly FontFamily GlyphFontFamily = FontFamily.Parse($"fonts:Inter#Inter, {EmojiFontName}, $Default");

    /// <summary>The colour emoji font the platform ships: Segoe UI Emoji, Apple Color Emoji or Noto Color Emoji.</summary>
    internal static string EmojiFontName =>
        OperatingSystem.IsWindows() ? "Segoe UI Emoji"
        : OperatingSystem.IsMacOS() ? "Apple Color Emoji"
        : "Noto Color Emoji";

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

    /// <summary>The theme's colour for this icon, bound to the theme resource that holds it.</summary>
    private static readonly StyledProperty<IBrush?> OwnBrushProperty =
        AvaloniaProperty.Register<IconPresenter, IBrush?>("OwnBrush");

    private bool _following;
    private IDisposable? _ownBrushBinding;

    static IconPresenter() => AffectsMeasure<IconPresenter>(SizeProperty);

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

    /// <summary>
    /// The theme resource that holds an icon's own colour. Only the variants of a theme that colours the icon
    /// define it, so switching theme, or between Dark and Light, changes the colour by itself.
    /// </summary>
    internal static string OwnColourKey(string iconId) => OwnColourPrefix + iconId;

    /// <inheritdoc />
    protected override LayoutSize MeasureOverride(LayoutSize availableSize)
    {
        if (Child is TextBlock glyph)
        {
            // A glyph's font line height is taller than Size; report the same Size × Size box as a drawn icon
            // (issue #821) so buttons and labels line up whether an icon is an image, path or emoji. Measure the
            // glyph unconstrained so Avalonia doesn't wrap or clip it.
            glyph.Measure(LayoutSize.Infinity);
            var size = Math.Max(0, Size);
            var pad = Padding;
            return new LayoutSize(
                Math.Min(availableSize.Width, size + pad.Left + pad.Right),
                Math.Min(availableSize.Height, size + pad.Top + pad.Bottom));
        }
        return base.MeasureOverride(availableSize);
    }

    /// <inheritdoc />
    protected override LayoutSize ArrangeOverride(LayoutSize finalSize)
    {
        if (Child is TextBlock glyph)
        {
            // Arrange the TextBlock at its full DesiredSize, centred on the Size × Size slot, so Avalonia
            // doesn't apply a layout clip to its extra font leading.
            var inner = new Rect(finalSize).Deflate(Padding);
            var w = Math.Max(inner.Width, glyph.DesiredSize.Width);
            var h = Math.Max(inner.Height, glyph.DesiredSize.Height);
            glyph.Arrange(new Rect(
                inner.X + (inner.Width - w) / 2,
                inner.Y + (inner.Height - h) / 2,
                w, h));
            return finalSize;
        }
        return base.ArrangeOverride(finalSize);
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IconLibrary.Changed += OnSetChanged;
        ActualThemeVariantChanged += OnVariantChanged;
        _following = true;
        BindOwnBrush();
        Rebuild();
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // The event is static: staying subscribed would keep this control alive for good.
        IconLibrary.Changed -= OnSetChanged;
        ActualThemeVariantChanged -= OnVariantChanged;
        _following = false;
        _ownBrushBinding?.Dispose();
        _ownBrushBinding = null;
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Off screen there's nothing to keep current; attaching rebuilds.
        if (!_following) return;
        if (change.Property == IconIdProperty)
            BindOwnBrush();
        if (change.Property == IconIdProperty || change.Property == FallbackTextProperty || change.Property == SizeProperty
            || change.Property == IsTabIconProperty)
            Rebuild();
        else if (change.Property == ForegroundProperty || change.Property == OwnBrushProperty)
            Recolour();
        else if (change.Property == IsEffectivelyEnabledProperty || change.Property == OpacityProperty)
            Fade();
    }

    private void OnSetChanged(object? sender, EventArgs e) => Rebuild();

    /// <summary>Dark and Light may have a picture each, so switching between them swaps the picture.</summary>
    private void OnVariantChanged(object? sender, EventArgs e)
    {
        if (Child is Image or SvgIconControl) Rebuild();
    }

    private static int s_warnedNoSkia;

    /// <summary>
    /// An SVG icon that costs more to draw than the budget allows, or that can't be drawn, is a broken icon: the glyph fallback takes its
    /// place, as for a PNG that won't decode. Told from the render thread, on every draw until it is replaced.
    /// A renderer that isn't Skia can draw no SVG at all, which no icon is to blame for, so that is only logged, once.
    /// </summary>
    internal void OnSvgBroken(SvgIconControl control, SvgDrawResult why)
    {
        if (why == SvgDrawResult.NoSkia)
        {
            if (Interlocked.Exchange(ref s_warnedNoSkia, 1) == 0)
                IconLibrary.Logger.LogWarning("SVG icons can't be drawn: the renderer isn't Skia");
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            control.File.MarkBroken(why);
            if (_following && ReferenceEquals(Child, control)) Rebuild();
        });
    }

    private void BindOwnBrush()
    {
        _ownBrushBinding?.Dispose();
        _ownBrushBinding = string.IsNullOrEmpty(IconId)
            ? null
            : Bind(OwnBrushProperty, this.GetResourceObservable(OwnColourKey(IconId), r => r as IBrush));
    }

    private void Rebuild()
    {
        // A set that doesn't have a protocol gets the default set's icon, so whether tabs show one at all
        // goes by the set in use, not by the one the icon comes from.
        if (IsTabIcon) IsVisible = IconLibrary.Current?.TabIcons == true;
        var icon = IconLibrary.Resolve(IconId);
        if (icon?.Image is { } image)
        {
            var file = image.For(ActualThemeVariant == ThemeVariant.Dark);
            if (file.Svg is not null && !file.IsBroken)
            {
                // Drawn as a vector at the icon's size, fitted inside it and centred, so it is sharp at any scaling.
                SvgIconControl? svg = null;
                svg = new SvgIconControl(file, why => OnSvgBroken(svg!, why)) { Width = Size, Height = Size };
                Child = svg;
                Recolour();
                return;
            }
            if (file.Bitmap is { } bitmap)
            {
                // The picture is scaled to the icon's size, with good quality, and keeps its proportions.
                var picture = new Image { Source = bitmap, Width = Size, Height = Size, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapInterpolationMode(picture, BitmapInterpolationMode.HighQuality);
                Child = picture;
                Recolour();
                return;
            }
        }

        // A picture that won't decode, or a drawing that is broken (logged when it failed), shows the fallback, as an ID no set has does.
        if (icon is null || icon.Glyph is not null || icon.Image is not null)
        {
            // A TextBlock inherits the foreground by itself; MeasureOverride/ArrangeOverride give it the same Size × Size box as drawn icons.
            Child = new TextBlock
            {
                Text = icon?.Glyph ?? (string.IsNullOrEmpty(FallbackText) ? NoFallback : FallbackText),
                FontSize = Math.Round(Size * GlyphScale),
                FontFamily = GlyphFontFamily,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Recolour();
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

    /// <summary>
    /// Draws the icon in its own colour if the theme gives it one, else in the foreground. Shapes don't
    /// inherit the foreground as text does, so they get it from here; a colour emoji keeps its own colours.
    /// </summary>
    private void Recolour()
    {
        var own = GetValue(OwnBrushProperty);
        if (Child is TextBlock glyph)
        {
            if (own is null) glyph.ClearValue(TextBlock.ForegroundProperty);
            else glyph.Foreground = own;
        }
        else if (Child is SvgIconControl svg)
        {
            // Only what currentColor means changes: the file's own colours stay.
            svg.Current = CurrentColour(own ?? Foreground);
        }
        else if (Child is Viewbox { Child: Canvas canvas })
        {
            var brush = own ?? Foreground;
            foreach (var path in canvas.Children.OfType<Shape>())
            {
                if (path.Tag is IconDrawMode.Fill) path.Fill = brush;
                else path.Stroke = brush;
            }
        }
        Fade();
    }

    /// <summary>
    /// The colour of <paramref name="brush"/>, for an SVG's <c>currentColor</c>, which is one colour. A brush that
    /// isn't a plain colour gets the text colour of the variant.
    /// </summary>
    private Color CurrentColour(IBrush? brush)
    {
        if (brush is ISolidColorBrush solid)
            return new Color((byte)Math.Round(solid.Color.A * solid.Opacity), solid.Color.R, solid.Color.G, solid.Color.B);
        // Plain light on Dark and dark on Light: worked out from the variant, not a colour the app chose.
        var grey = ActualThemeVariant == ThemeVariant.Dark ? byte.MaxValue : byte.MinValue;
        return new Color(byte.MaxValue, grey, grey, grey);
    }

    /// <summary>
    /// A disabled button greys its foreground, which an icon with its own colour ignores, so that icon is
    /// faded instead. Where a style already fades the whole control, as on the toolbar, that is enough.
    /// </summary>
    private void Fade()
    {
        if (Child is null) return;
        // A picture keeps its own colours whatever the foreground is, so it is always faded like one with an own colour.
        // So is an SVG, unless it is drawn only in currentColor: that follows the foreground, which the button greys.
        var keepsOwnColours = Child is Image || (Child is SvgIconControl svg && svg.Document.HasFixedColour);
        var fade = (GetValue(OwnBrushProperty) is not null || keepsOwnColours) && !IsEffectivelyEnabled && Opacity >= 1;
        Child.Opacity = fade ? DisabledOpacity : 1;
    }
}
