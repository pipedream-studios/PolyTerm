using Avalonia.Media;

namespace PolyTerm.App.Icons;

/// <summary>How an icon is drawn: its path data stroked or filled, or a text glyph.</summary>
internal enum IconDrawMode
{
    Stroke,
    Fill,
    Glyph,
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

/// <summary>One icon: a text glyph, or paths drawn in <paramref name="Style"/> in a square <paramref name="ViewBox"/> units wide.</summary>
internal sealed record IconDefinition(IReadOnlyList<Geometry> Paths, string? Glyph, IconStyle Style, double ViewBox);

/// <summary>Icons by stable ID, as loaded by <see cref="IconSetLoader"/> (issue #450).</summary>
/// <param name="TabIcons">Whether session tabs show the protocol's icon while this set is in use (issue #451).</param>
internal sealed record IconSet(string Id, string Name, IReadOnlyDictionary<string, IconDefinition> Icons, bool TabIcons = true);
