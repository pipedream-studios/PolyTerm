using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace PolyTerm.App.Icons.Svg;

/// <summary>
/// Draws an <see cref="SvgDocument"/> on the Skia canvas Avalonia renders to (issue #600), through <see cref="SvgPainter"/>.
/// Created inside <c>Render</c> with <c>DrawingContext.Custom</c>. The icon is drawn into <paramref name="bounds"/>,
/// in the coordinates the context had when it was added.
/// </summary>
/// <param name="document">What to draw.</param>
/// <param name="bounds">Where to draw it, fitted inside and centred.</param>
/// <param name="current">What <c>currentColor</c> means where the file sets no <c>color</c> itself.</param>
/// <param name="onBroken">
/// Called, from the render thread and each time the operation is drawn, with why nothing was drawn: the icon costs
/// more than <see cref="SvgPainter.BudgetFactor"/> allows, drawing it failed, or the renderer isn't Skia. Whoever owns
/// the icon can then show something else in its place instead of an icon with parts missing.
/// </param>
internal sealed class SvgDrawOperation(SvgDocument document, Rect bounds, Color current, Action<SvgDrawResult>? onBroken = null)
    : ICustomDrawOperation
{
    /// <inheritdoc />
    public Rect Bounds => bounds;

    /// <inheritdoc />
    public bool HitTest(Point p) => bounds.Contains(p);

    /// <inheritdoc />
    public bool Equals(ICustomDrawOperation? other) =>
        other is SvgDrawOperation o && ReferenceEquals(document, o.Document) && bounds == o.Bounds && current == o.Current;

    private SvgDocument Document => document;

    private Color Current => current;

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public void Render(ImmediateDrawingContext context)
    {
        if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature)
        {
            onBroken?.Invoke(SvgDrawResult.NoSkia);
            return;
        }

        using var lease = feature.Lease();
        SvgDrawResult result;
        try
        {
            result = SvgPainter.Draw(
                lease.SkCanvas,
                document,
                new SKRect((float)bounds.Left, (float)bounds.Top, (float)bounds.Right, (float)bounds.Bottom),
                new SKColor(current.R, current.G, current.B, current.A));
        }
        catch (Exception)
        {
            // On the render thread, where nothing else would catch it. No icon may take the app down.
            result = SvgDrawResult.Failed;
        }

        if (result != SvgDrawResult.Drawn) onBroken?.Invoke(result);
    }
}
