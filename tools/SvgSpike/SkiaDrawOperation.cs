using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace SvgSpike;

/// <summary>Draws an SvgDocument on the Skia canvas that Avalonia is rendering to.</summary>
internal sealed class SkiaDrawOperation(SvgDocument doc, Rect bounds, Color current) : ICustomDrawOperation
{
    public Rect Bounds => bounds;
    public bool HitTest(Point p) => bounds.Contains(p);
    public bool Equals(ICustomDrawOperation? other) => false;
    public void Dispose() { }

    public void Render(ImmediateDrawingContext context)
    {
        var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (feature is null) return;
        using var lease = feature.Lease();
        SkiaPainter.Draw(lease.SkCanvas, doc, new SKRect(0, 0, (float)bounds.Width, (float)bounds.Height),
            new SKColor(current.R, current.G, current.B, current.A));
    }
}
