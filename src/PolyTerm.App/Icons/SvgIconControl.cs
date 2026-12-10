using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using PolyTerm.App.Icons.Svg;

namespace PolyTerm.App.Icons;

/// <summary>
/// Shows one SVG icon file as a vector (issue #602): <see cref="IconPresenter"/>'s child while the icon in use is an
/// SVG. Drawing happens on the render thread, through <see cref="SvgDrawOperation"/>, at whatever size and display
/// scaling the control has, so there is no bitmap to go blurry or to keep per size. Changing <see cref="Current"/>
/// only redraws it, which is all a theme switch needs.
/// </summary>
internal sealed class SvgIconControl : Control
{
    private readonly Action<SvgDrawResult> _onBroken;
    private Color _current;

    /// <param name="file">The SVG file to draw.</param>
    /// <param name="onBroken">Told, from the render thread, why nothing was drawn (see <see cref="SvgDrawOperation"/>).</param>
    public SvgIconControl(IconImageFile file, Action<SvgDrawResult> onBroken)
    {
        File = file;
        Document = file.Svg ?? throw new ArgumentException("The file isn't an SVG.", nameof(file));
        _onBroken = onBroken;
    }

    /// <summary>The file being drawn.</summary>
    public IconImageFile File { get; }

    /// <summary>What is drawn.</summary>
    public SvgDocument Document { get; }

    /// <summary>What <c>currentColor</c> means where the file sets no <c>color</c> of its own.</summary>
    public Color Current
    {
        get => _current;
        set
        {
            if (_current == value) return;
            _current = value;
            InvalidateVisual();
        }
    }

    /// <inheritdoc />
    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.Custom(new SvgDrawOperation(Document, new Rect(Bounds.Size), _current, _onBroken));
    }
}
