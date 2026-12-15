using System.Globalization;
using Avalonia.Media;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>
/// What a theme's icons and font look like on one variant's colours, for the Browse and Installed lists
/// (issue #629). Only a description until a list row is drawn: nothing here reads an image or an SVG file.
/// </summary>
/// <param name="Set">The set the icons are drawn from. A theme that names none gets the default set.</param>
/// <param name="IconColors">Icons that have a colour of their own in this variant, by icon ID.</param>
/// <param name="Window">The variant's window colour, which the sample is drawn on.</param>
/// <param name="Text">The variant's normal text colour.</param>
/// <param name="Dark">Whether this is the Dark variant: an image icon may have a file for each.</param>
/// <param name="SampleText">The line to show in the theme's font, or null if there is none to show.</param>
/// <param name="SampleFamily">The font <paramref name="SampleText"/> is drawn in.</param>
/// <param name="SampleSize">The size <paramref name="SampleText"/> is drawn at.</param>
/// <param name="FontNote">What to say instead of a sample when the theme's font isn't installed here, or null.</param>
/// <param name="Description">A text equivalent for screen readers and the tooltip, such as "Icons: outline. Font: Inter 13".</param>
internal sealed record ThemeSample(
    IconSet? Set, IReadOnlyDictionary<string, Color> IconColors, Color Window, Color Text, bool Dark,
    string? SampleText, FontFamily SampleFamily, double SampleSize, string? FontNote, string Description);

/// <summary>Works out a <see cref="ThemeSample"/> (issue #629).</summary>
internal static class ThemePreview
{
    /// <summary>
    /// The icons shown, chosen to differ most between sets: a folder, an SSH session, a Remote Desktop session and a
    /// settings icon. Four, because a row has one group for each variant.
    /// </summary>
    public static readonly IReadOnlyList<string> IconIds =
        ["tree.folder", "protocol.ssh", "protocol.rdp", "action.toolbar.customise"];

    /// <summary>The icon <paramref name="iconId"/> as <paramref name="set"/> draws it, else as the default set does, else null.</summary>
    public static IconDefinition? Resolve(IconSet? set, string iconId) =>
        (set is not null && set.Icons.TryGetValue(iconId, out var icon) ? icon : null)
        ?? IconLibrary.BuiltIn.GetValueOrDefault(IconLibrary.DefaultSetId)?.Icons.GetValueOrDefault(iconId);

    /// <summary>How the set draws its icons, in a few words: <c>outline</c>, <c>filled</c>, <c>emoji or text symbols</c>, <c>images</c> or <c>mixed</c>.</summary>
    public static string StyleName(IconSet? set)
    {
        var styles = IconIds.Select(id => Resolve(set, id)).OfType<IconDefinition>()
            .Select(icon => icon.Image is not null ? "images"
                : icon.Glyph is not null ? "emoji or text symbols"
                : icon.Style.Mode == IconDrawMode.Fill ? "filled" : "outline")
            .Distinct().ToList();
        return styles.Count == 1 ? styles[0] : "mixed";
    }

    /// <param name="theme">The theme.</param>
    /// <param name="variant">The variant to show, which is the theme's Dark or its Light.</param>
    /// <param name="dark">Whether <paramref name="variant"/> is the Dark one.</param>
    /// <param name="window">The variant's window colour, as it looks (nothing is see-through).</param>
    /// <param name="baseColors">What the variant's colours are laid over.</param>
    /// <param name="isInstalled">Whether a font family is installed on this computer.</param>
    public static ThemeSample Describe(
        ThemeDefinition theme, ThemeVariantDefinition variant, bool dark, Color window, ThemeBase baseColors,
        Func<string, bool> isInstalled)
    {
        var text = ColorContrast.Over(baseColors.PrimaryText(dark), window);
        var icons = $"Icons: {StyleName(theme.Icons)}";

        var family = theme.Font?.Family is { } f && !string.IsNullOrWhiteSpace(f) ? f.Trim() : null;
        var size = theme.Font?.Size;
        string description;
        string? sampleText = null, note = null;
        var sampleFamily = InterfaceFont.FontFamilyFor(InterfaceFont.DefaultFamily);
        var sampleSize = InterfaceFont.DefaultSize;
        var isDefaultFamily = family is null || family.Equals(InterfaceFont.DefaultFamily, StringComparison.OrdinalIgnoreCase);

        if (family is null && size is null)
        {
            description = $"{icons}. Font: not set, so the default";
        }
        else if (!isDefaultFamily && !isInstalled(family!))
        {
            // Not drawn in another font, which would look like the theme's.
            note = $"{family} isn't installed here";
            description = $"{icons}. Font: {family}, which isn't installed on this computer";
        }
        else
        {
            sampleText = theme.Name;
            if (!isDefaultFamily) sampleFamily = InterfaceFont.FontFamilyFor(family!);
            if (size is { } own) sampleSize = own;
            description = $"{icons}. Font: {(isDefaultFamily ? InterfaceFont.DefaultFamily : family)} {sampleSize.ToString("0.#", CultureInfo.InvariantCulture)}";
        }

        return new ThemeSample(theme.Icons, variant.IconColors, window, text, dark, sampleText, sampleFamily, sampleSize, note, description);
    }
}
