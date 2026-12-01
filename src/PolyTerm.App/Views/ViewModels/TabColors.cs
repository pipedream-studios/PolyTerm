namespace PolyTerm.App.ViewModels;

/// <summary>
/// Named colours a session tab's header text can use - set per tab (right-click the tab) or as a connection's
/// default (its "tabColor" setting, e.g. red for production). Stored by name, so a theme can change the shades
/// without touching saved profiles. The shades are the <c>PolyTerm.TabColor.&lt;Name&gt;</c> colour tokens in
/// Themes/Tokens.axaml (issue #448).
/// </summary>
public static class TabColors
{
    public static IReadOnlyList<string> All { get; } = ["Red", "Orange", "Yellow", "Green", "Teal", "Blue", "Purple", "Pink"];

    /// <summary>The canonical spelling of <paramref name="name"/>, or null if it isn't one of <see cref="All"/>.</summary>
    public static string? Normalize(string? name) =>
        All.FirstOrDefault(c => c.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The colour token for <paramref name="name"/> (case-insensitive), or null for null/unknown.</summary>
    public static string? ResourceKey(string? name) =>
        Normalize(name) is { } canonical ? $"PolyTerm.TabColor.{canonical}" : null;
}
