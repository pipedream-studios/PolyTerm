using PolyTerm.Engine;

namespace PolyTerm.App.Vault;

/// <summary>Finds the entry a saved reference points at, for the edit dialogs to name.</summary>
internal static class CredentialEntries
{
    /// <summary>
    /// The entry, or null if the store doesn't have it. A store that can't be listed, always or just now, is asked
    /// what the reference says instead (issues #405, #646). Throws what the provider throws.
    /// </summary>
    public static async Task<CredentialSummary?> FindAsync(ICredentialProvider provider, CredentialReference reference)
    {
        if (provider is ICredentialDescriber describer) return describer.Describe(reference);
        if (provider is ICredentialLookup lookup && !await lookup.CanListAsync().ConfigureAwait(false))
            return lookup.DescribeUnlisted(reference);

        var items = await provider.BrowseAsync().ConfigureAwait(false);
        return items.FirstOrDefault(i => provider is ICredentialMatcher matcher
            ? matcher.IsSameItem(reference, i)
            : i.ItemRef == reference.ItemRef);
    }
}
