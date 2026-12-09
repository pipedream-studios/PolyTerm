using SkiaSharp;
using Svg;
using Svg.Model;
using Svg.Skia;

namespace SvgSpike;

/// <summary>The library option: Svg.Skia drawing straight to a SkiaSharp canvas.</summary>
public static class SvgSkiaRunner
{
    /// <summary>The library's own switches for untrusted files: no external resources, secure static processing.</summary>
    public static SvgParameters Hardened(System.Drawing.Color? currentColor = null) => new(null, null)
    {
        CurrentColor = currentColor,
        LoadOptions = new SvgDocumentLoadOptions
        {
            ProcessingMode = SvgProcessingMode.SecureStatic,
            ExternalResources = SvgExternalResourcePolicy.Disabled,
        },
    };

    public static byte[] Render(string path, int w, int h, bool hardened = false, SKColor? currentColor = null)
    {
        using var svg = new SKSvg();
        var picture = hardened
            ? svg.Load(path, Hardened(currentColor is { } c ? System.Drawing.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue) : null))
            : svg.Load(path);
        return Draw(picture ?? throw new InvalidDataException("Svg.Skia returned no picture"), w, h);
    }

    public static byte[] RenderText(string svgText, int w, int h, bool hardened, SKColor? currentColor = null)
    {
        using var svg = new SKSvg();
        var picture = hardened
            ? svg.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svgText)), Hardened(currentColor is { } c ? System.Drawing.Color.FromArgb(c.Alpha, c.Red, c.Green, c.Blue) : null))
            : svg.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svgText)));
        return Draw(picture ?? throw new InvalidDataException("Svg.Skia returned no picture"), w, h);
    }

    private static byte[] Draw(SKPicture picture, int w, int h)
    {
        var cull = picture.CullRect;
        if (cull.Width <= 0 || cull.Height <= 0) throw new InvalidDataException("empty picture");
        using var bitmap = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(w / cull.Width, h / cull.Height);
        canvas.Translate(-cull.Left, -cull.Top);
        canvas.DrawPicture(picture);
        using var image = SKImage.FromBitmap(bitmap);
        return image.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }
}
