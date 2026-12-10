using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons.Svg;

namespace PolyTerm.App.Icons;

/// <summary>How an icon is drawn: its path data stroked or filled, a text glyph, or an image file.</summary>
internal enum IconDrawMode
{
    Stroke,
    Fill,
    Glyph,
    Image,
}

/// <summary>A set's drawing style. An icon may override the set's. The colour is never part of it: that comes from the theme.</summary>
/// <param name="Mode">How the icon is drawn.</param>
/// <param name="StrokeWidth">Line width in view box units, for <see cref="IconDrawMode.Stroke"/>.</param>
/// <param name="LineCap">How stroked lines end.</param>
/// <param name="LineJoin">How stroked lines meet.</param>
internal sealed record IconStyle(IconDrawMode Mode, double StrokeWidth, PenLineCap LineCap, PenLineJoin LineJoin)
{
    /// <summary>What a set that says nothing gets: a 2-unit stroke with round ends and corners.</summary>
    public static IconStyle Default { get; } = new(IconDrawMode.Stroke, 2, PenLineCap.Round, PenLineJoin.Round);
}

/// <summary>
/// One image file from a theme's folder: a PNG (issue #572) or an SVG (issue #602), already checked. A PNG keeps its
/// bytes and its size from the header; decoding waits for the first time it is drawn, so a theme that isn't in use
/// costs memory for its bytes only. An SVG was read when the set was, because only reading it shows whether it is
/// one the app can draw; what is kept is the small drawing tree, and the file is drawn from that as a vector.
/// Nothing disposes a set that is replaced; the picture is released when it is collected.
/// </summary>
internal sealed class IconImageFile : IDisposable
{
    private readonly byte[] _bytes;
    private Bitmap? _bitmap;
    private bool _failed;

    /// <summary>A PNG file, whose bytes and size from the header have been checked.</summary>
    public IconImageFile(string name, byte[] bytes, int width, int height)
    {
        Name = name;
        _bytes = bytes;
        Size = new PixelSize(width, height);
    }

    /// <summary>An SVG file that the reader accepted.</summary>
    public IconImageFile(string name, SvgDocument svg)
    {
        Name = name;
        _bytes = [];
        Svg = svg;
        Size = new PixelSize(
            (int)Math.Clamp(Math.Round(svg.Width), 1, IconImageReader.MaxSide),
            (int)Math.Clamp(Math.Round(svg.Height), 1, IconImageReader.MaxSide));
    }

    /// <summary>The file's name as the set gives it, such as <c>icons/new.png</c>.</summary>
    public string Name { get; }

    /// <summary>The size in pixels: from a PNG's header, or the size an SVG asks for (which only gives its proportions).</summary>
    public PixelSize Size { get; }

    /// <summary>The drawing, if this is an SVG file.</summary>
    public SvgDocument? Svg { get; }

    /// <summary>Whether an SVG turned out not to be drawable, as drawing it was tried (that is logged, once).</summary>
    public bool IsBroken { get; private set; }

    /// <summary>
    /// Notes that this SVG costs more to draw than the budget allows (<see cref="SvgDrawResult.OverBudget"/>), so it is a
    /// broken icon, and logs that the first time. UI thread only.
    /// </summary>
    public void MarkBroken()
    {
        if (IsBroken) return;
        IsBroken = true;
        IconLibrary.Logger.LogWarning("Icon image {Name} can't be drawn: it takes more drawing than an icon may use", Name);
    }

    /// <summary>The picture of a PNG, or null if the file turns out not to decode (that is logged, once) or is an SVG. UI thread only.</summary>
    public Bitmap? Bitmap
    {
        get
        {
            if (_bitmap is not null || _failed || Svg is not null) return _bitmap;
            try
            {
                _bitmap = new Bitmap(new MemoryStream(_bytes, writable: false));
            }
            catch (Exception ex)
            {
                // Passing the header check doesn't make a file a picture. The icon shows its fallback.
                _failed = true;
                IconLibrary.Logger.LogWarning("Icon image {Name} can't be drawn: {Reason}", Name, ex.Message);
            }
            return _bitmap;
        }
    }

    /// <summary>Releases the decoded picture. Anything still showing it must be redrawn first.</summary>
    public void Dispose()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _failed = false;
    }
}

/// <summary>An icon's image: one file for Dark and one for Light, which may be the same file.</summary>
internal sealed record IconImage(IconImageFile Dark, IconImageFile Light)
{
    /// <summary>The file for the Dark or the Light variant.</summary>
    public IconImageFile For(bool dark) => dark ? Dark : Light;
}

/// <summary>
/// One icon: a text glyph, an image, or paths drawn in <paramref name="Style"/> in a square
/// <paramref name="ViewBox"/> units wide. An image keeps its own colours, and has no style.
/// </summary>
internal sealed record IconDefinition(
    IReadOnlyList<Geometry> Paths, string? Glyph, IconStyle Style, double ViewBox, IconImage? Image = null);

/// <summary>Icons by stable ID, as loaded by <see cref="IconSetLoader"/> (issue #450).</summary>
/// <param name="TabIcons">Whether session tabs show the protocol's icon while this set is in use (issue #451).</param>
internal sealed record IconSet(string Id, string Name, IReadOnlyDictionary<string, IconDefinition> Icons, bool TabIcons = true);
