using System.Text.Json;
using Avalonia.Media;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;

namespace PolyTerm.App.Themes;

/// <summary>
/// Reads a terminal colour scheme (<c>scheme.json</c> format v1, docs/themes.md) from a stream, wherever it came
/// from (issue #673). A scheme is data only: names and colours as hex strings. Unlike a theme, it is one palette
/// that has to be whole, so a file with anything wrong in its colours or its name is refused, with the reason in
/// the log. Unknown sections are ignored. Doesn't need Avalonia to be running.
/// </summary>
internal static class TerminalSchemeLoader
{
    public const int FormatVersion = 1;

    /// <summary>The most a <c>scheme.json</c> may be. A whole scheme is about 1 KiB.</summary>
    public const int MaxFileBytes = 32 * 1024;

    public const int MaxNameLength = IconSetLoader.MaxNameLength;
    public const int MaxDescriptionLength = ThemeLoader.MaxDescriptionLength;

    /// <summary>How many ANSI colours a scheme has: 0-7 normal, 8-15 bright.</summary>
    public const int AnsiCount = 16;

    /// <summary>The colours a scheme's <c>colors</c> object must have besides <c>ansi</c>, in the record's order.</summary>
    public static IReadOnlyList<string> NamedColors { get; } = ["foreground", "background", "cursor", "selection"];

    /// <summary>The scheme in <paramref name="stream"/>, or null if it was refused. Never throws.</summary>
    /// <param name="stream">The scheme's <c>scheme.json</c>.</param>
    /// <param name="source">Where it came from, for the log lines.</param>
    /// <param name="logger">Gets the reason for anything refused or ignored.</param>
    public static TerminalColorScheme? Load(Stream stream, string source, ILogger logger)
    {
        try
        {
            var bytes = DataFile.ReadCapped(stream, MaxFileBytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            return Read(document.RootElement, source, logger);
        }
        catch (Exception ex)
        {
            // Everything, not just the expected parse errors: no file may take the app down.
            logger.LogWarning("Terminal scheme {Source} was rejected: {Reason}", source, ex.Message);
            return null;
        }
    }

    private static TerminalColorScheme Read(JsonElement root, string source, ILogger logger)
    {
        if (root.ValueKind != JsonValueKind.Object) throw Reject("it isn't a JSON object");
        if (!root.TryGetProperty("formatVersion", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != FormatVersion)
            throw Reject($"formatVersion must be {FormatVersion}");

        var id = Text(root, "id", MaxNameLength, required: true)!;
        // The name is what settings store, so a bad one can't quietly become the ID.
        var name = Text(root, "name", MaxNameLength, required: false) ?? id;
        if (name != name.Trim()) throw Reject("its name starts or ends with a space");
        var author = About(root, "author", MaxNameLength);
        var license = About(root, "license", MaxNameLength);
        var description = About(root, "description", MaxDescriptionLength);
        IgnoreOthers(root, "", "formatVersion", "id", "name", "author", "license", "description", "colors");

        if (!root.TryGetProperty("colors", out var colors) || colors.ValueKind != JsonValueKind.Object)
            throw Reject("it has no \"colors\" object");
        IgnoreOthers(colors, "colors.", [.. NamedColors, "ansi"]);
        var named = NamedColors.Select(color => Color(colors, color)).ToArray();

        if (!colors.TryGetProperty("ansi", out var ansi) || ansi.ValueKind != JsonValueKind.Array
            || ansi.GetArrayLength() != AnsiCount)
            throw Reject($"colors.ansi must be a list of {AnsiCount} colours");
        var palette = ansi.EnumerateArray()
            .Select((value, index) => Hex(value) ?? throw Reject($"colors.ansi[{index}] isn't a colour such as #RRGGBB"))
            .ToArray();

        return new TerminalColorScheme(name, named[0], named[1], named[2], named[3], palette)
        {
            Id = id, Author = author, License = license, Description = description,
        };

        void IgnoreOthers(JsonElement owner, string path, params string[] known)
        {
            foreach (var property in owner.EnumerateObject())
                if (!known.Contains(property.Name, StringComparer.Ordinal))
                    logger.LogInformation("Terminal scheme {Source}: \"{Path}{Section}\" isn't used by this version; ignored.",
                        source, path, property.Name.Length <= MaxNameLength ? property.Name : property.Name[..MaxNameLength] + "…");
        }

        // Text about the scheme that only the scheme list shows: a bad one is dropped, not the scheme.
        string? About(JsonElement owner, string property, int maxLength)
        {
            try
            {
                return Text(owner, property, maxLength, required: false);
            }
            catch (InvalidDataException ex)
            {
                logger.LogWarning("Terminal scheme {Source}: {Reason}; ignored.", source, ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// The string property, null if it is missing and not <paramref name="required"/>, or throws if it is there but
    /// isn't plain text of 1 to <paramref name="maxLength"/> characters.
    /// </summary>
    private static string? Text(JsonElement owner, string property, int maxLength, bool required)
    {
        if (!owner.TryGetProperty(property, out var value))
            return required ? throw Reject($"it has no {property}") : null;
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > maxLength || !ThemeLoader.IsPlainText(text))
            throw Reject($"its {property} isn't plain text of 1 to {maxLength} characters");
        return text;
    }

    private static Color Color(JsonElement colors, string name) =>
        colors.TryGetProperty(name, out var value) && Hex(value) is { } color
            ? color
            : throw Reject($"colors.{name} is missing or isn't a colour such as #RRGGBB");

    /// <summary>
    /// A colour written as #RRGGBB, and in no other way. A terminal draws its colours opaque, so a scheme has no
    /// use for an alpha channel.
    /// </summary>
    private static Color? Hex(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: 7 } text
        && text[0] == '#'
        && text.Skip(1).All(char.IsAsciiHexDigit)
        && Avalonia.Media.Color.TryParse(text, out var color)
            ? color
            : null;

    private static InvalidDataException Reject(string reason) => new(reason);
}
