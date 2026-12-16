using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Path = Avalonia.Controls.Shapes.Path;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Views;

/// <summary>
/// A few of a theme's icons and a line in its font, on one variant's colours (issue #629), for the Manage Themes
/// lists. The icons are drawn from the theme's own set, which isn't the set in use, so this doesn't go through
/// <see cref="IconPresenter"/>. It is built when the row is first drawn, and the list only draws the rows on screen:
/// an SVG file is read, and a PNG decoded, for those four icons and no others.
/// </summary>
internal sealed class ThemeSampleView : Border
{
    private const double IconSize = 16;

    public ThemeSampleView()
    {
        CornerRadius = new CornerRadius(3);
        Padding = new Thickness(6, 4);
        BorderThickness = new Thickness(1);
        HorizontalAlignment = HorizontalAlignment.Left;
        MaxWidth = 220;
        ClipToBounds = true;
    }

    /// <inheritdoc />
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not ThemeSample sample)
        {
            Child = null;
            return;
        }

        var text = new ImmutableSolidColorBrush(sample.Text);
        Background = new ImmutableSolidColorBrush(sample.Window);
        BorderBrush = new ImmutableSolidColorBrush(ColorContrast.Over(new Color(64, sample.Text.R, sample.Text.G, sample.Text.B), sample.Window));
        TextElement.SetForeground(this, text);
        ToolTip.SetTip(this, sample.Description);
        // One thing to a screen reader, whatever it is made of.
        AutomationProperties.SetName(this, sample.Description);

        var icons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (var id in ThemePreview.IconIds)
            icons.Children.Add(Icon(sample, id));
        var rows = new StackPanel { Spacing = 3 };
        rows.Children.Add(icons);

        if (sample.SampleText is { } line)
        {
            rows.Children.Add(new TextBlock
            {
                Text = line,
                FontFamily = sample.SampleFamily,
                FontSize = sample.SampleSize,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = text,
            });
        }
        else if (sample.FontNote is { } note)
        {
            // In the default font and muted, so that it can't be taken for the theme's own.
            rows.Children.Add(new TextBlock
            {
                Text = note,
                FontSize = 11,
                FontStyle = FontStyle.Italic,
                // Whole, because the font's name is the point of it.
                TextWrapping = TextWrapping.Wrap,
                Foreground = new ImmutableSolidColorBrush(sample.Text, 0.7),
            });
        }
        Child = rows;
    }

    /// <summary>One icon from the theme's set (or the default set's, for one the set doesn't have), as <see cref="IconPresenter"/> would draw it.</summary>
    private static Control Icon(ThemeSample sample, string id)
    {
        var icon = ThemePreview.Resolve(sample.Set, id);
        Color? own = sample.IconColors.TryGetValue(id, out var color) ? color : null;
        var colour = own ?? sample.Text;
        var brush = new ImmutableSolidColorBrush(colour);
        var frame = new Panel { Width = IconSize, Height = IconSize };

        if (icon?.Image is { } image)
        {
            var file = image.For(sample.Dark);
            // Only for the four icons: the file is read, or decoded, now and not when the theme was listed.
            if (file.IsSvgFile && file.ReadSvg() is null && file.Svg is not null && !file.IsBroken)
            {
                frame.Children.Add(new SvgIconControl(file, _ => { }) { Width = IconSize, Height = IconSize, Current = colour });
                return frame;
            }
            if (!file.IsSvgFile && file.Bitmap is { } bitmap)
            {
                var picture = new Image { Source = bitmap, Width = IconSize, Height = IconSize, Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapInterpolationMode(picture, Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality);
                frame.Children.Add(picture);
                return frame;
            }
            // A file that can't be drawn: the default set's glyph, as the app does for the icons in use.
            icon = ThemePreview.Resolve(null, id);
        }

        if (icon is null || icon.Glyph is not null || icon.Paths.Count == 0)
        {
            frame.Children.Add(new TextBlock
            {
                Text = icon?.Glyph ?? "?",
                FontSize = Math.Round(IconSize * 0.9),
                FontFamily = IconPresenter.GlyphFontFamily,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                // A colour emoji keeps its own colours whatever this is.
                Foreground = brush,
            });
            return frame;
        }

        var canvas = new Canvas { Width = icon.ViewBox, Height = icon.ViewBox };
        foreach (var geometry in icon.Paths)
        {
            var path = new Path { Data = geometry };
            if (icon.Style.Mode == IconDrawMode.Fill)
            {
                path.Fill = brush;
            }
            else
            {
                path.Stroke = brush;
                path.StrokeThickness = icon.Style.StrokeWidth;
                path.StrokeLineCap = icon.Style.LineCap;
                path.StrokeJoin = icon.Style.LineJoin;
            }
            canvas.Children.Add(path);
        }
        frame.Children.Add(new Viewbox { Width = IconSize, Height = IconSize, Child = canvas });
        return frame;
    }
}
