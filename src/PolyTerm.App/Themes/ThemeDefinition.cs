using Avalonia.Media;
using PolyTerm.App.Icons;

namespace PolyTerm.App.Themes;

/// <summary>A theme, as loaded and checked by <see cref="ThemeLoader"/> (issue #452): colours and icons together.</summary>
/// <param name="Id">The stable ID the settings store.</param>
/// <param name="Name">The name the user picks it by.</param>
/// <param name="Icons">The theme's icon set: a built-in one or its own. Null means the default set.</param>
/// <param name="Dark">The Dark variant, or null if the theme has none. At least one of the two is set.</param>
/// <param name="Light">The Light variant, or null if the theme has none.</param>
internal sealed record ThemeDefinition(
    string Id, string Name, IconSet? Icons, ThemeVariantDefinition? Dark, ThemeVariantDefinition? Light)
{
    /// <summary>Whether the user's Dark, Light or System Default choice means anything for this theme.</summary>
    public bool HasBothVariants => Dark is not null && Light is not null;

    /// <summary>Who made the theme, or null if it doesn't say.</summary>
    public string? Author { get; init; }

    /// <summary>The theme's licence, such as <c>MIT</c>, or null if it doesn't say.</summary>
    public string? License { get; init; }

    /// <summary>A sentence or two about the theme, or null if it has none.</summary>
    public string? Description { get; init; }

    /// <summary>The UI font the theme asks for (issue #528), or null if it leaves the font alone.</summary>
    public ThemeFont? Font { get; init; }
}

/// <summary>
/// A theme's UI font (issue #528), for both variants. Either part may be left out. The loader has checked the
/// family's name and that the size is within <see cref="InterfaceFont.MinSize"/> to <see cref="InterfaceFont.MaxSize"/>;
/// whether the family is installed is only known where the theme is used.
/// </summary>
/// <param name="Family">An installed font family's name, or null to keep the default.</param>
/// <param name="Size">The size of normal text, or null to keep the default.</param>
internal sealed record ThemeFont(string? Family, double? Size);

/// <summary>One variant of a theme. Everything here has passed the loader's checks.</summary>
/// <param name="Overrides">
/// Colours by the name a theme file uses (a <c>PolyTerm.…</c> token or a <see cref="ThemeBase.FluentNames"/> name),
/// laid over the base's own. Empty for a variant that changes none.
/// </param>
/// <param name="IconColors">Icons that have a colour of their own, by icon ID.</param>
/// <param name="SuggestedTerminalScheme">A terminal colour scheme that suits the variant (see <see cref="ThemeManager.SuggestedTerminalScheme"/>); the name of a built-in or installed scheme. The loader keeps a name that is neither (issue #674): terminals use the default scheme until one of that name is installed.</param>
internal sealed record ThemeVariantDefinition(
    IReadOnlyDictionary<string, Color> Overrides,
    IReadOnlyDictionary<string, Color> IconColors,
    string? SuggestedTerminalScheme)
{
    /// <summary>A variant that is the base Dark or Light, unchanged.</summary>
    public static ThemeVariantDefinition Unchanged { get; } = new(
        new Dictionary<string, Color>(), new Dictionary<string, Color>(), null);

    /// <summary>Whether it differs from its base, and so needs a theme variant of its own.</summary>
    public bool ChangesColours => Overrides.Count > 0 || IconColors.Count > 0;
}
