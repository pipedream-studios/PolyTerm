using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Media;

namespace PolyTerm.App.Theming;

/// <summary>
/// SPIKE (#440), throwaway. Shows an icon by stable ID from the selected pack. Colour always comes from the
/// inherited foreground (the theme), never from the pack. Falls back to <see cref="FallbackText"/>.
/// </summary>
internal sealed class IconPresenter : Decorator
{
    public static readonly StyledProperty<string?> IconIdProperty =
        AvaloniaProperty.Register<IconPresenter, string?>(nameof(IconId));

    public static readonly StyledProperty<string?> FallbackTextProperty =
        AvaloniaProperty.Register<IconPresenter, string?>(nameof(FallbackText));

    public static readonly StyledProperty<double> SizeProperty =
        AvaloniaProperty.Register<IconPresenter, double>(nameof(Size), 16);

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<IconPresenter>();

    public string? IconId { get => GetValue(IconIdProperty); set => SetValue(IconIdProperty, value); }
    public string? FallbackText { get => GetValue(FallbackTextProperty); set => SetValue(FallbackTextProperty, value); }
    public double Size { get => GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public IBrush? Foreground { get => GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        IconPacks.Changed += OnPackChanged;
        Rebuild();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        IconPacks.Changed -= OnPackChanged;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IconIdProperty || change.Property == FallbackTextProperty || change.Property == SizeProperty)
            Rebuild();
    }

    private void OnPackChanged(object? sender, EventArgs e) => Rebuild();

    private void Rebuild()
    {
        var icon = IconPacks.Resolve(IconId);
        if (icon is null || icon.Glyph is not null)
        {
            var text = new TextBlock
            {
                Text = icon?.Glyph ?? FallbackText ?? "?",
                FontSize = Size * 0.9,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            };
            text.Bind(TextBlock.ForegroundProperty, this.GetObservable(ForegroundProperty));
            Child = text;
            return;
        }

        var canvas = new Canvas { Width = icon.ViewBox, Height = icon.ViewBox };
        foreach (var geometry in icon.Paths)
        {
            var path = new Avalonia.Controls.Shapes.Path { Data = geometry };
            if (icon.Style.Mode == "fill")
            {
                path.Bind(Shape.FillProperty, this.GetObservable(ForegroundProperty));
            }
            else
            {
                path.StrokeThickness = icon.Style.StrokeWidth;
                path.StrokeLineCap = icon.Style.LineCap;
                path.StrokeJoin = icon.Style.LineJoin;
                path.Bind(Shape.StrokeProperty, this.GetObservable(ForegroundProperty));
            }
            canvas.Children.Add(path);
        }
        Child = new Viewbox { Width = Size, Height = Size, Child = canvas };
    }
}
