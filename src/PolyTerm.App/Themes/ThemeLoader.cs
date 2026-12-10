using System.Globalization;
using System.Text;
using System.Text.Json;
using Avalonia.Media;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// Reads a theme (<c>theme.json</c> format v1, docs/themes.md) from a stream, wherever it came from (issue
/// #452). A theme is data only: names, colours as hex strings, and an icon set. No XAML is ever loaded, so
/// nothing in a theme can run code. A file that can't be used at all is rejected with a log line; a single bad
/// or unreadable entry is dropped with one, and the rest of the theme still loads. Unknown sections are
/// ignored. Needs Avalonia to be running, for the base colours and any icons of the theme's own.
/// </summary>
internal static class ThemeLoader
{
    public const int FormatVersion = 1;
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxColors = 256;
    public const int MaxIconColors = IconSetLoader.MaxIcons;

    /// <summary>The value of <c>icons</c> that means the icon set in the theme's own folder.</summary>
    public const string OwnIcons = "./icons.json";

    public const int MaxDescriptionLength = 512;

    private const int MaxNameLength = IconSetLoader.MaxNameLength;

    /// <summary>The theme in <paramref name="stream"/>, or null if it was rejected. Never throws.</summary>
    /// <param name="stream">The theme's <c>theme.json</c>.</param>
    /// <param name="source">Where it came from, for the log lines.</param>
    /// <param name="openOwnIcons">Opens the <c>icons.json</c> beside it. Only called if the theme asks for it.</param>
    /// <param name="builtInSets">The built-in icon sets by ID, including the default one.</param>
    /// <param name="baseColors">What the theme's colours are laid over, for the checks.</param>
    /// <param name="logger">Gets the reason for anything rejected or dropped.</param>
    /// <param name="openOwnImage">
    /// Opens an image file of the theme by the name its icon set gives it (<c>icons/new.png</c>), or returns null
    /// if there is none (issue #572). Null if the theme can't have image files: one that uses them is then
    /// refused its icons.
    /// </param>
    public static ThemeDefinition? Load(Stream stream, string source, Func<Stream?> openOwnIcons,
        IReadOnlyDictionary<string, IconSet> builtInSets, ThemeBase baseColors, ILogger logger,
        Func<string, Stream?>? openOwnImage = null)
    {
        try
        {
            var bytes = DataFile.ReadCapped(stream, MaxFileBytes);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            return new Reader(source, openOwnIcons, openOwnImage, builtInSets, baseColors, logger).Theme(document.RootElement);
        }
        catch (Exception ex)
        {
            // Everything, not just the expected parse errors: no file may take the app down.
            logger.LogWarning("Theme {Source} was rejected: {Reason}", source, ex.Message);
            return null;
        }
    }

    private sealed class Reader(string source, Func<Stream?> openOwnIcons, Func<string, Stream?>? openOwnImage,
        IReadOnlyDictionary<string, IconSet> builtInSets, ThemeBase baseColors, ILogger logger)
    {
        public ThemeDefinition Theme(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object) throw Reject("it isn't a JSON object");
            if (!root.TryGetProperty("formatVersion", out var version)
                || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != FormatVersion)
                throw Reject($"formatVersion must be {FormatVersion}");

            var id = Name(root, "id") ?? throw Reject("it has no id, or its id isn't a short string");
            var name = About(root, "name", MaxNameLength) ?? id;
            var author = About(root, "author", MaxNameLength);
            var license = About(root, "license", MaxNameLength);
            var description = About(root, "description", MaxDescriptionLength);
            IgnoreOthers(root, "", "formatVersion", "id", "name", "author", "license", "description", "icons", "fonts", "variants");

            var icons = Icons(root);
            var font = Font(root);

            if (!root.TryGetProperty("variants", out var variants) || variants.ValueKind != JsonValueKind.Object)
                throw Reject("it has no \"variants\" object");
            IgnoreOthers(variants, "variants.", "dark", "light");
            var dark = Variant(variants, "dark", true, icons);
            var light = Variant(variants, "light", false, icons);
            if (dark is null && light is null) throw Reject("it has neither a \"dark\" nor a \"light\" variant");

            return new ThemeDefinition(id, name, icons, dark, light)
            {
                Author = author, License = license, Description = description, Font = font,
            };
        }

        /// <summary>
        /// The theme's UI font (issue #528), or null if it sets none it can use. A bad family or size is dropped on
        /// its own, with a log line. Whether the family is installed isn't checked here: that depends on the machine.
        /// </summary>
        private ThemeFont? Font(JsonElement root)
        {
            if (!root.TryGetProperty("fonts", out var fonts)) return null;
            if (fonts.ValueKind != JsonValueKind.Object)
            {
                logger.LogWarning("Theme {Source}: \"fonts\" isn't a JSON object; ignored.", source);
                return null;
            }
            IgnoreOthers(fonts, "fonts.", "ui");
            if (!fonts.TryGetProperty("ui", out var ui)) return null;
            if (ui.ValueKind != JsonValueKind.Object)
            {
                logger.LogWarning("Theme {Source}: \"fonts.ui\" isn't a JSON object; ignored.", source);
                return null;
            }
            IgnoreOthers(ui, "fonts.ui.", "family", "size");

            string? family = null;
            if (ui.TryGetProperty("family", out _))
            {
                family = Name(ui, "family")?.Trim();
                if (family is null || !InterfaceFont.IsUsableFamilyName(family))
                {
                    logger.LogWarning(
                        "Theme {Source}: fonts.ui.family isn't one font's name of 1 to {Max} characters, without , # : / or \\; ignored.",
                        source, MaxNameLength);
                    family = null;
                }
            }

            double? size = null;
            if (ui.TryGetProperty("size", out var sizeValue))
            {
                if (sizeValue.ValueKind == JsonValueKind.Number && sizeValue.TryGetDouble(out var number)
                    && number >= InterfaceFont.MinSize && number <= InterfaceFont.MaxSize)
                    size = number;
                else
                    logger.LogWarning("Theme {Source}: fonts.ui.size isn't a number from {Min} to {Max}; ignored.",
                        source, InterfaceFont.MinSize, InterfaceFont.MaxSize);
            }

            return family is null && size is null ? null : new ThemeFont(family, size);
        }

        /// <summary>
        /// Text about the theme that the user is shown, or null if it has none or it can't be used. Control and
        /// formatting characters aren't allowed: they could break up a menu or make text read as something else.
        /// </summary>
        private string? About(JsonElement root, string property, int maxLength)
        {
            if (!root.TryGetProperty(property, out _)) return null;
            if (Name(root, property, maxLength) is { } text && !text.EnumerateRunes().Any(IsInvisible)) return text;
            logger.LogWarning("Theme {Source}: its {Property} isn't plain text of 1 to {Max} characters; ignored.",
                source, property, maxLength);
            return null;
        }

        private static bool IsInvisible(Rune rune) => Rune.GetUnicodeCategory(rune)
            is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

        /// <summary>The set the theme names, or null for the default one. A bad choice costs the theme its icons, not itself.</summary>
        private IconSet? Icons(JsonElement root)
        {
            if (!root.TryGetProperty("icons", out _)) return null;
            var wanted = Name(root, "icons");
            if (wanted == OwnIcons)
            {
                try
                {
                    using var stream = openOwnIcons();
                    // The icon loader logs why it rejects a set.
                    if (stream is not null && IconSetLoader.Load(stream, $"{source} ({OwnIcons})", logger, openOwnImage) is { } own)
                        return own;
                }
                catch (Exception ex)
                {
                    logger.LogWarning("Theme {Source}: {Icons} couldn't be opened: {Reason}", source, OwnIcons, ex.Message);
                }
            }
            else if (wanted is not null && builtInSets.TryGetValue(wanted, out var builtIn))
            {
                return builtIn;
            }
            logger.LogWarning("Theme {Source}: its icons can't be used, so it gets the default set.", source);
            return null;
        }

        private ThemeVariantDefinition? Variant(JsonElement variants, string name, bool dark, IconSet? icons)
        {
            if (!variants.TryGetProperty(name, out var variant)) return null;
            if (variant.ValueKind != JsonValueKind.Object) throw Reject($"the \"{name}\" variant isn't a JSON object");
            IgnoreOthers(variant, $"variants.{name}.", "colors", "iconColors", "suggestedTerminalScheme");

            var colors = Colors(variant, "colors", MaxColors, name, baseColors.IsColourName, "isn't a colour a theme can set");
            DropUnreadableColors(colors, name, dark);

            var iconColors = Colors(variant, "iconColors", MaxIconColors, name,
                iconId => icons?.Icons.ContainsKey(iconId) == true
                    || builtInSets.GetValueOrDefault(IconLibrary.DefaultSetId)?.Icons.ContainsKey(iconId) == true,
                "isn't an icon ID");
            DropIconColorsThatDoNothing(iconColors, icons, name, dark);
            DropFaintIconColors(iconColors, colors, name, dark);

            string? scheme = null;
            if (variant.TryGetProperty("suggestedTerminalScheme", out _))
            {
                scheme = Name(variant, "suggestedTerminalScheme");
                if (scheme is null)
                    logger.LogWarning("Theme {Source}: the {Variant} variant's suggestedTerminalScheme isn't a short string; ignored.",
                        source, name);
                else if (!PolyTerm.App.Surfaces.Terminal.TerminalColorScheme.Exists(scheme))
                {
                    logger.LogWarning("Theme {Source}: the {Variant} variant's suggestedTerminalScheme \"{Scheme}\" isn't a terminal colour scheme; ignored.",
                        source, name, scheme);
                    scheme = null;
                }
            }
            return new ThemeVariantDefinition(colors, iconColors, scheme);
        }

        /// <summary>The entries of a "colors" or "iconColors" object that have a known name and a valid colour.</summary>
        private Dictionary<string, Color> Colors(JsonElement variant, string section, int max, string variantName,
            Func<string, bool> isKnown, string unknownReason)
        {
            var colors = new Dictionary<string, Color>(StringComparer.Ordinal);
            if (!variant.TryGetProperty(section, out var element)) return colors;
            if (element.ValueKind != JsonValueKind.Object)
            {
                logger.LogWarning("Theme {Source}: the {Variant} variant's \"{Section}\" isn't a JSON object; ignored.",
                    source, variantName, section);
                return colors;
            }

            var count = 0;
            foreach (var property in element.EnumerateObject())
            {
                if (++count > max) throw Reject($"\"{section}\" has more than {max} entries");
                if (property.Name.Length > MaxNameLength || !isKnown(property.Name))
                    logger.LogWarning("Theme {Source} ({Variant}): \"{Name}\" in {Section} {Reason}; ignored.",
                        source, variantName, Shortened(property.Name), section, unknownReason);
                else if (Hex(property.Value) is { } color)
                    colors[property.Name] = color;
                else
                    logger.LogWarning("Theme {Source} ({Variant}): \"{Name}\" in {Section} isn't a colour such as #RRGGBB or #AARRGGBB; ignored.",
                        source, variantName, property.Name, section);
            }
            return colors;
        }

        /// <summary>
        /// The contrast check: text that falls below <see cref="ColorContrast.Text"/> goes back to the base's
        /// colour. Surfaces come first, because everything else is checked against what is left of them.
        /// </summary>
        private void DropUnreadableColors(Dictionary<string, Color> colors, string variantName, bool dark)
        {
            // The normal text colour isn't a theme's to change, so a surface it can't be read on has to go.
            foreach (var surface in new[] { ThemeBase.WindowBackground, ThemeBase.PanelBackground, ThemeBase.ChromeBackground })
            {
                if (!colors.ContainsKey(surface)) continue;
                var ratio = ColorContrast.Ratio(baseColors.PrimaryText(dark), Surface(colors, surface, dark));
                if (ratio < ColorContrast.Text) Drop(colors, surface, variantName, "the normal text on it", ratio, ColorContrast.Text);
            }

            foreach (var rule in TextRule.All)
            {
                // Text the theme leaves alone, on a background it leaves alone, is the base's business.
                if (!Sets(rule.Text) && !Sets(rule.Background)) continue;
                if (Worst(colors, rule, dark) is not { } ratio || ratio >= ColorContrast.Text) continue;

                if (Sets(rule.Text))
                {
                    Drop(colors, rule.Text, variantName, "this text", ratio, ColorContrast.Text);
                    if (Worst(colors, rule, dark) is not { } again || again >= ColorContrast.Text) continue;
                    ratio = again;
                }
                // The base's text can't be read on the theme's background either, so that goes too.
                if (Sets(rule.Background)) Drop(colors, rule.Background!, variantName, $"{rule.Text} on it", ratio, ColorContrast.Text);
            }

            bool Sets(string? name) => name is not null && colors.ContainsKey(name);
        }

        /// <summary>The lowest contrast <paramref name="rule"/>'s text has anywhere it is drawn, or null if it has no colour.</summary>
        private double? Worst(Dictionary<string, Color> colors, TextRule rule, bool dark)
        {
            if (Effective(colors, rule.Text, dark) is not { } text) return null;
            double? worst = null;
            foreach (var name in rule.Surfaces)
            {
                var surface = Surface(colors, name, dark);
                if (rule.Background is { } backgroundName && Effective(colors, backgroundName, dark) is { } background)
                    Check(ColorContrast.Over(background, surface));
                if (rule.Background is null || rule.AlsoOnSurface)
                    Check(surface);
            }
            return worst;

            void Check(Color under)
            {
                var ratio = ColorContrast.Ratio(text, under);
                if (worst is null || ratio < worst) worst = ratio;
            }
        }

        /// <summary>
        /// An icon's colour only reaches an SVG through <c>currentColor</c> (issue #602). For a variant's SVG file that
        /// draws nothing the theme's colour can reach, the entry would do nothing, so it is dropped with a log line and
        /// the theme's author finds out.
        /// </summary>
        private void DropIconColorsThatDoNothing(Dictionary<string, Color> iconColors, IconSet? icons, string variantName, bool dark)
        {
            foreach (var iconId in iconColors.Keys.ToList())
            {
                if (icons?.Icons.GetValueOrDefault(iconId)?.Image?.For(dark) is not { Svg.FollowsThemeColor: false } file) continue;
                iconColors.Remove(iconId);
                logger.LogWarning(
                    "Theme {Source} ({Variant}): \"{Name}\" in iconColors does nothing: {File} has no currentColor that follows the theme (it has none, or sets its own color); ignored.",
                    source, variantName, iconId, file.Name);
            }
        }

        private void DropFaintIconColors(Dictionary<string, Color> iconColors, Dictionary<string, Color> colors,
            string variantName, bool dark)
        {
            // Where icons are drawn: the toolbar, and the window itself.
            Color[] surfaces =
            [
                Surface(colors, ThemeBase.ChromeBackground, dark), Surface(colors, ThemeBase.WindowBackground, dark),
            ];
            foreach (var (iconId, color) in iconColors.ToList())
            {
                var ratio = surfaces.Min(surface => ColorContrast.Ratio(color, surface));
                if (ratio < ColorContrast.Graphic)
                    Drop(iconColors, iconId, variantName, "this icon", ratio, ColorContrast.Graphic);
            }
        }

        private void Drop(Dictionary<string, Color> colors, string name, string variantName, string what, double ratio, double least)
        {
            colors.Remove(name);
            logger.LogWarning(
                "Theme {Source} ({Variant}): \"{Name}\" was dropped: {What} would have a contrast of {Ratio:0.00}:1, below {Least}:1.",
                source, variantName, name, what, ratio, least);
        }

        private Color? Effective(Dictionary<string, Color> colors, string name, bool dark) =>
            colors.TryGetValue(name, out var own) ? own : baseColors.Get(name, dark);

        /// <summary>A surface as it looks: opaque, over the window's background.</summary>
        private Color Surface(Dictionary<string, Color> colors, string name, bool dark)
        {
            var baseWindow = baseColors.Window(dark);
            var window = colors.TryGetValue(ThemeBase.WindowBackground, out var own)
                ? ColorContrast.Over(own, baseWindow)
                : baseWindow;
            if (name == ThemeBase.WindowBackground) return window;
            return Effective(colors, name, dark) is { } color ? ColorContrast.Over(color, window) : window;
        }

        private void IgnoreOthers(JsonElement owner, string path, params string[] known)
        {
            foreach (var property in owner.EnumerateObject())
                if (!known.Contains(property.Name, StringComparer.Ordinal))
                    logger.LogInformation("Theme {Source}: \"{Path}{Section}\" isn't used by this version; ignored.",
                        source, path, Shortened(property.Name));
        }
    }

    /// <summary>The string property, or null if it is missing, empty, overlong or not a string.</summary>
    private static string? Name(JsonElement owner, string property, int maxLength = MaxNameLength)
    {
        if (!owner.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return !string.IsNullOrWhiteSpace(text) && text.Length <= maxLength ? text : null;
    }

    /// <summary>A colour written as #RRGGBB or #AARRGGBB, and in no other way, so the format stays small.</summary>
    private static Color? Hex(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: 7 or 9 } text
        && text[0] == '#'
        && text.Skip(1).All(char.IsAsciiHexDigit)
        && Color.TryParse(text, out var color)
            ? color
            : null;

    private static string Shortened(string text) => text.Length <= MaxNameLength ? text : text[..MaxNameLength] + "…";

    private static InvalidDataException Reject(string reason) => new(reason);
}
