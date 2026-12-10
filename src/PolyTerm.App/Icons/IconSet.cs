using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.Logging;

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
/// One image file from a theme's folder (issue #572): its bytes, already checked, and the size from its header.
/// Decoding waits for the first time it is drawn, so a theme that isn't in use costs memory for its bytes only.
/// Nothing disposes a set that is replaced; the picture is released when it is collected.
/// </summary>
internal sealed class IconImageFile(string name, byte[] bytes, int width, int height) : IDisposable
{
    private Bitmap? _bitmap;
    private bool _failed;

    /// <summary>The file's name as the set gives it, such as <c>icons/new.png</c>.</summary>
    public string Name { get; } = name;

    /// <summary>The size in pixels, from the file's header.</summary>
    public PixelSize Size { get; } = new(width, height);

    /// <summary>The picture, or null if the file turns out not to decode (that is logged, once). UI thread only.</summary>
    public Bitmap? Bitmap
    {
        get
        {
            if (_bitmap is not null || _failed) return _bitmap;
            try
            {
                _bitmap = new Bitmap(new MemoryStream(bytes, writable: false));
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
