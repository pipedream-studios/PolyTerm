namespace PolyTerm.Engine;

/// <summary>
/// Resolves credential references against a backing secret store (OS keychain, KeePass, Bitwarden).
/// PolyTerm does not implement its own vault — every provider defers to a store the user already runs.
/// </summary>
public interface ICredentialProvider
{
    /// <summary>Stable identifier used in <see cref="CredentialReference.ProviderId"/>, e.g. "os-keychain".</summary>
    string ProviderId { get; }

    /// <summary>Human-readable name shown in the credential picker UI.</summary>
    string DisplayName { get; }

    /// <summary>Whether the backing store is currently reachable/unlocked (e.g. is the KeePassRPC plugin running, or the Bitwarden session logged in and unlocked?).</summary>
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    /// <summary>Resolves a reference to its actual secret material. Caller owns disposing the result.</summary>
    Task<CredentialMaterial> ResolveAsync(CredentialReference reference, CancellationToken ct = default);

    /// <summary>
    /// Lists available items (metadata only, no secrets) for the credential picker UI. Items in the store's trash
    /// may be included with <see cref="CredentialSummary.InTrash"/> set; callers offering items to pick leave them out.
    /// </summary>
    Task<IReadOnlyList<CredentialSummary>> BrowseAsync(CancellationToken ct = default);
}

/// <summary>
/// Implemented by an <see cref="ICredentialProvider"/> that can describe a saved reference from the reference
/// alone. For a store that can't be listed, so looking the item up through
/// <see cref="ICredentialProvider.BrowseAsync"/> would never find it (issue #405).
/// </summary>
public interface ICredentialDescriber
{
    /// <summary>
    /// What <paramref name="reference"/> says about its item. The store isn't read, so this can't tell whether
    /// the item is still there.
    /// </summary>
    CredentialSummary Describe(CredentialReference reference);
}

/// <summary>
/// Implemented by an <see cref="ICredentialProvider"/> whose store can't always be listed (issue #646). While it
/// can't, the picker asks for the items for one address instead of calling
/// <see cref="ICredentialProvider.BrowseAsync"/>.
/// </summary>
public interface ICredentialLookup
{
    /// <summary>Whether the store can be listed now. Asked each time: it can be a setting in the vault.</summary>
    Task<bool> CanListAsync(CancellationToken ct = default);

    /// <summary>The items the store has for <paramref name="address"/>, such as <c>ssh://host:22</c>. Metadata only.</summary>
    Task<IReadOnlyList<CredentialSummary>> LookUpAsync(string address, CancellationToken ct = default);

    /// <summary>What to turn on to have items listed, as a sentence: shown when there's no address to look up.</summary>
    string ListingHint { get; }

    /// <summary>What <paramref name="reference"/> says about its item, for while the store can't be listed.</summary>
    CredentialSummary DescribeUnlisted(CredentialReference reference);
}

/// <summary>
/// Implemented by an <see cref="ICredentialProvider"/> whose saved references can differ from the listed item's
/// (issue #655). Without it, a listed item is the saved one when their <c>ItemRef</c>s are equal.
/// </summary>
public interface ICredentialMatcher
{
    /// <summary>Whether <paramref name="listed"/> is the item <paramref name="saved"/> points at.</summary>
    bool IsSameItem(CredentialReference saved, CredentialSummary listed);
}

/// <summary>Implemented by an <see cref="ICredentialProvider"/> whose <see cref="ICredentialProvider.BrowseAsync"/> can succeed while leaving items out.</summary>
public interface ICredentialBrowseNotice
{
    /// <summary>What the last <see cref="ICredentialProvider.BrowseAsync"/> left out and what to do about it, for the picker to show; null if there's nothing to say.</summary>
    string? BrowseNotice { get; }
}
