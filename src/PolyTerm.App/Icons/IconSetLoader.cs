using System.Text.Json;
using Avalonia.Media;
using Microsoft.Extensions.Logging;

namespace PolyTerm.App.Icons;

/// <summary>
/// Reads an icon set (format v1, docs/icon-sets.md) from a stream, wherever it came from. A set is data
/// only: path data, which only Avalonia's <see cref="StreamGeometry"/> parses, text glyphs, and PNG files
/// checked by <see cref="IconImageReader"/> (issue #572), so nothing in it can run code. A set that is broken
/// or over a limit is rejected whole, with a log line saying why.
/// Unknown fields are ignored. Needs Avalonia to be running, to parse the paths.
/// </summary>
internal static class IconSetLoader
{
    public const int FormatVersion = 1;
    public const int MaxFileBytes = 1024 * 1024;
    public const int MaxIcons = 512;
    public const int MaxPathsPerIcon = 16;
    public const int MaxPathLength = 4096;

    /// <summary>In UTF-16 units: room for any one emoji, including joined ones.</summary>
    public const int MaxGlyphLength = 16;

    /// <summary>For the set's ID and name, and each icon's ID.</summary>
    public const int MaxNameLength = 128;

    private const double MaxViewBox = 1024;

    /// <summary>The set in <paramref name="stream"/>, or null if it was rejected. Never throws.</summary>
    /// <param name="stream">The set's JSON.</param>
    /// <param name="source">Where it came from, for the log line.</param>
    /// <param name="logger">Gets the reason a set was rejected.</param>
    /// <param name="openImage">
    /// Opens an image file by the name the set gives it (<c>icons/new.png</c>), or returns null if there is none.
    /// Null if the set can't have image files, as the built-in ones can't: an icon with an image rejects the set.
    /// </param>
    public static IconSet? Load(Stream stream, string source, ILogger logger, Func<string, Stream?>? openImage = null)
    {
        try
        {
            var bytes = DataFile.ReadCapped(stream, MaxFileBytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            return Read(document.RootElement, new IconImageReader(openImage));
        }
        catch (Exception ex)
        {
            // Everything, not just the expected parse errors: no file may take the app down.
            logger.LogWarning("Icon set {Source} was rejected: {Reason}", source, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The names of the image files an icon set's JSON asks for (<c>icons/new.png</c>), without opening any of them
    /// (issue #574): what removing or replacing an installed theme needs to know to clean up after it. Only names the
    /// loader would accept are returned, so none can point outside the <c>icons/</c> folder. A file that can't be
    /// read as JSON names nothing. Never throws.
    /// </summary>
    public static IReadOnlyList<string> ImageNames(ReadOnlyMemory<byte> json)
    {
        var names = new List<string>();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } root
                || !root.TryGetProperty("icons", out var icons) || icons.ValueKind != JsonValueKind.Object)
                return names;
            foreach (var icon in icons.EnumerateObject())
            {
                if (icon.Value.ValueKind != JsonValueKind.Object || !icon.Value.TryGetProperty("image", out var image)) continue;
                if (image.ValueKind == JsonValueKind.Object)
                {
                    Add(image, "dark");
                    Add(image, "light");
                }
                else
                {
                    Add(image);
                }
            }
        }
        catch (Exception)
        {
            // Not JSON, or too deep: it names nothing.
        }
        return names;

        void Add(JsonElement element, string? property = null)
        {
            if (property is not null && !element.TryGetProperty(property, out element)) return;
            if (element.ValueKind == JsonValueKind.String && element.GetString() is { } name
                && IconImageReader.WhyNotAName(name) is null && !names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }
    }

    private static IconSet Read(JsonElement root, IconImageReader images)
    {
        if (root.ValueKind != JsonValueKind.Object) throw Reject("it isn't a JSON object");
        if (!root.TryGetProperty("formatVersion", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != FormatVersion)
            throw Reject($"formatVersion must be {FormatVersion}");

        var id = Text(root, "id", MaxNameLength) ?? throw Reject("it has no id");
        var name = Text(root, "name", MaxNameLength) ?? id;
        var viewBox = Positive(root, "viewBox", MaxViewBox) ?? 24;
        var style = Style(root, IconStyle.Default);
        var tabIcons = Flag(root, "tabIcons") ?? true;

        if (!root.TryGetProperty("icons", out var iconsElement) || iconsElement.ValueKind != JsonValueKind.Object)
            throw Reject("it has no \"icons\" object");

        var icons = new Dictionary<string, IconDefinition>(StringComparer.Ordinal);
        var count = 0;
        foreach (var property in iconsElement.EnumerateObject())
        {
            if (++count > MaxIcons) throw Reject($"it has more than {MaxIcons} icons");
            if (property.Name.Length > MaxNameLength) throw Reject($"an icon ID is longer than {MaxNameLength} characters");
            try
            {
                icons[property.Name] = Icon(property.Value, style, viewBox, images);
            }
            catch (Exception ex)
            {
                throw Reject($"icon \"{property.Name}\": {ex.Message}");
            }
        }
        return new IconSet(id, name, icons, tabIcons);
    }

    private static IconDefinition Icon(JsonElement icon, IconStyle setStyle, double viewBox, IconImageReader images)
    {
        if (icon.ValueKind != JsonValueKind.Object) throw Reject("it isn't a JSON object");
        var style = Style(icon, setStyle);
        var glyph = Text(icon, "glyph", MaxGlyphLength);
        var hasPaths = icon.TryGetProperty("paths", out var paths);

        if (icon.TryGetProperty("image", out var image))
        {
            if (glyph is not null || hasPaths) throw Reject("it has an image as well as a glyph or paths");
            return new IconDefinition([], null, style with { Mode = IconDrawMode.Image }, viewBox, Image(image, images));
        }

        if (glyph is not null)
        {
            if (hasPaths) throw Reject("it has both a glyph and paths");
            return new IconDefinition([], glyph, style with { Mode = IconDrawMode.Glyph }, viewBox);
        }

        if (!hasPaths || paths.ValueKind != JsonValueKind.Array) throw Reject("it needs a \"glyph\", an \"image\" or a \"paths\" array");
        if (style.Mode == IconDrawMode.Glyph) throw Reject("it has paths, so its style must be \"stroke\" or \"fill\"");
        var count = paths.GetArrayLength();
        if (count is 0 or > MaxPathsPerIcon) throw Reject($"it must have 1 to {MaxPathsPerIcon} paths");

        var geometries = new List<Geometry>(count);
        foreach (var path in paths.EnumerateArray())
        {
            var data = path.ValueKind == JsonValueKind.String ? path.GetString() : null;
            if (string.IsNullOrWhiteSpace(data)) throw Reject("a path isn't a string of path data");
            if (data.Length > MaxPathLength) throw Reject($"a path is longer than {MaxPathLength} characters");
            if (HasValueAfterClose(data)) throw Reject("a path has a value after \"z\", which takes none");
            geometries.Add(StreamGeometry.Parse(data));
        }
        return new IconDefinition(geometries, null, style, viewBox);
    }

    /// <summary>
    /// Whether anything Avalonia's path parser takes for a value follows a <c>z</c>. It then closes the figure again and
    /// again without ever reading the value (Avalonia 12.2.2), so such a path must not reach it.
    /// </summary>
    private static bool HasValueAfterClose(string data)
    {
        var closed = false;
        foreach (var c in data)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (closed && (c is ',' or '-' or '.' || char.IsDigit(c))) return true;
            closed = c is 'z' or 'Z';
        }
        return false;
    }

    /// <summary>An "image": the name of one file for Dark and Light, or an object naming one for each.</summary>
    private static IconImage Image(JsonElement image, IconImageReader images)
    {
        if (image.ValueKind == JsonValueKind.String)
        {
            var both = images.Read(image.GetString()!);
            return new IconImage(both, both);
        }
        if (image.ValueKind != JsonValueKind.Object || !image.TryGetProperty("dark", out var dark)
            || !image.TryGetProperty("light", out var light))
            throw Reject("\"image\" must be a file name, or an object with a \"dark\" and a \"light\" file name");
        return new IconImage(images.Read(FileName(dark)), images.Read(FileName(light)));

        static string FileName(JsonElement name) => name.ValueKind == JsonValueKind.String
            ? name.GetString()!
            : throw Reject("a file name in \"image\" isn't a string");
    }

    /// <summary><paramref name="owner"/>'s "style", laid over <paramref name="inherited"/>.</summary>
    private static IconStyle Style(JsonElement owner, IconStyle inherited)
    {
        if (!owner.TryGetProperty("style", out var style)) return inherited;
        if (style.ValueKind != JsonValueKind.Object) throw Reject("\"style\" isn't a JSON object");
        return new IconStyle(
            Choice(style, "mode", inherited.Mode,
                ("stroke", IconDrawMode.Stroke), ("fill", IconDrawMode.Fill), ("glyph", IconDrawMode.Glyph)),
            Positive(style, "strokeWidth", MaxViewBox) ?? inherited.StrokeWidth,
            Choice(style, "lineCap", inherited.LineCap,
                ("round", PenLineCap.Round), ("square", PenLineCap.Square), ("butt", PenLineCap.Flat)),
            Choice(style, "lineJoin", inherited.LineJoin,
                ("round", PenLineJoin.Round), ("miter", PenLineJoin.Miter), ("bevel", PenLineJoin.Bevel)));
    }

    private static T Choice<T>(JsonElement owner, string name, T inherited, params ReadOnlySpan<(string Text, T Value)> choices)
    {
        if (Text(owner, name, MaxNameLength) is not { } text) return inherited;
        foreach (var choice in choices)
            if (choice.Text == text) return choice.Value;
        throw Reject($"\"{name}\" has an unknown value");
    }

    /// <summary>The string property, or null if there is none. Rejects an empty, overlong or non-string value.</summary>
    private static string? Text(JsonElement owner, string name, int maxLength)
    {
        if (!owner.TryGetProperty(name, out var value)) return null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return !string.IsNullOrWhiteSpace(text) && text.Length <= maxLength
            ? text
            : throw Reject($"\"{name}\" must be a string of 1 to {maxLength} characters");
    }

    /// <summary>The true or false property, or null if there is none. Rejects any other value.</summary>
    private static bool? Flag(JsonElement owner, string name)
    {
        if (!owner.TryGetProperty(name, out var value)) return null;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw Reject($"\"{name}\" must be true or false");
    }

    /// <summary>The number property, or null if there is none. Rejects anything outside (0, <paramref name="max"/>].</summary>
    private static double? Positive(JsonElement owner, string name, double max)
    {
        if (!owner.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && number > 0 && number <= max
            ? number
            : throw Reject($"\"{name}\" must be a number above 0, up to {max}");
    }

    private static InvalidDataException Reject(string reason) => new(reason);
}
