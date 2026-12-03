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

/// <summary>Implemented by an <see cref="ICredentialProvider"/> whose <see cref="ICredentialProvider.BrowseAsync"/> can succeed while leaving items out.</summary>
public interface ICredentialBrowseNotice
{
    /// <summary>What the last <see cref="ICredentialProvider.BrowseAsync"/> left out and what to do about it, for the picker to show; null if there's nothing to say.</summary>
    string? BrowseNotice { get; }
}
