using PolyTerm.App.Surfaces.Terminal;

namespace PolyTerm.App.Themes;

/// <summary>
/// Every terminal colour scheme the app can use (issue #673): the built-in ones in their order, then the installed
/// ones by name. Names are matched ignoring case, as settings have always been. Lists that offer schemes, and
/// anything that looks one up by a saved name, use this rather than <see cref="TerminalColorScheme.BuiltIn"/>.
/// </summary>
internal sealed class TerminalSchemes
{
    /// <param name="installed">The installed schemes, whose names are already known not to clash (<see cref="InstalledSchemes.Load()"/>).</param>
    public TerminalSchemes(IReadOnlyList<TerminalColorScheme> installed)
    {
        Installed = installed;
        All = [.. TerminalColorScheme.BuiltIn, .. installed];
    }

    /// <summary>Only the built-in schemes: what the app has before it loads the installed ones, and in tests.</summary>
    public static TerminalSchemes BuiltInOnly { get; } = new([]);

    /// <summary>The built-in schemes, then the installed ones.</summary>
    public IReadOnlyList<TerminalColorScheme> All { get; }

    /// <summary>The installed schemes, by name.</summary>
    public IReadOnlyList<TerminalColorScheme> Installed { get; }

    /// <summary>The scheme called <paramref name="name"/> (case-insensitive), or null for null or a name that isn't one.</summary>
    public TerminalColorScheme? Get(string? name) =>
        name is null ? null : All.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The scheme called <paramref name="name"/>, or <see cref="TerminalColorScheme.Default"/> for null or a name that isn't one.</summary>
    public TerminalColorScheme Find(string? name) => Get(name) ?? TerminalColorScheme.Default;

    /// <summary>Whether <paramref name="name"/> is a scheme, built in or installed (case-insensitive).</summary>
    public bool Exists(string? name) => Get(name) is not null;
}
