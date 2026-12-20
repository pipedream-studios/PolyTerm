namespace PolyTerm.Engine.Credentials;

/// <summary>
/// What a connection saves for a KeePassXC entry (issue #655): the entry's UUID, and a URL that finds it, since
/// KeePassXC can only be asked for the entries of a URL. Kept as <c>&lt;uuid&gt; &lt;url&gt;</c>.
/// </summary>
/// <param name="Uuid">The entry, in KeePassXC's hex form.</param>
/// <param name="Url">The entry's own URL from the full list, or the address it was found under.</param>
internal sealed record KeePassXcReference(string Uuid, string Url)
{
    public string ItemRef => $"{Uuid} {Url}";

    /// <summary>What to ask KeePassXC for. It counts a URL with no scheme, such as <c>host</c>, as <c>https</c>.</summary>
    public string LookupUrl => Url.Contains("://", StringComparison.Ordinal) ? Url : $"https://{Url}";

    /// <summary>The reference in <paramref name="itemRef"/>, or null if it isn't one.</summary>
    public static KeePassXcReference? Parse(string itemRef)
    {
        var space = itemRef.IndexOf(' ', StringComparison.Ordinal);
        return space <= 0 ? null : new(itemRef[..space], itemRef[(space + 1)..]);
    }
}
