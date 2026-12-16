using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PolyTerm.Engine;
using PolyTerm.Engine.Credentials;

namespace PolyTerm.App;

/// <summary>
/// Removes the OS keychain entry a profile's saved password lived in, once nothing refers to it (issue #617).
/// A password saved from Edit Connection, Edit Folder, the login prompt or an import is stored under
/// <c>PolyTerm/{profileId}</c>; clearing, replacing or inheriting over it, or deleting the profile, would
/// otherwise leave it in the keychain for good.
/// </summary>
internal static class OsKeychainCleanup
{
    private const string KeyPrefix = "PolyTerm/";

    /// <summary>
    /// The keychain key behind <paramref name="reference"/>, if it is a profile's own saved password, otherwise
    /// null. Strict on purpose: other things PolyTerm keeps in the keychain (the Bitwarden session, under
    /// <c>PolyTerm/Bitwarden/…</c>) and entries from other providers must never be deleted from here.
    /// </summary>
    internal static string? OwnedKey(CredentialReference? reference)
    {
        if (reference is not { ProviderId: OsKeychainProvider.Id } owned) return null;

        // ItemRef is "key|username", as OsKeychainProvider.WriteAsync makes it.
        var key = owned.ItemRef.Split('|', 2)[0];
        return key.StartsWith(KeyPrefix, StringComparison.Ordinal)
            && Guid.TryParseExact(key.AsSpan(KeyPrefix.Length), "D", out _)
                ? key
                : null;
    }

    /// <summary>
    /// Deletes the keychain entry behind <paramref name="previous"/>, unless it isn't a profile's own password
    /// or a saved profile still refers to it (a duplicate shares its original's entry, and a new password
    /// replaces the old one under the same key). Call it after the profile change has been saved, so that the
    /// store shows what still refers to the entry and a failed save doesn't lose the password. Best effort: a
    /// failure is logged, not thrown, because the save or delete it follows has already succeeded.
    /// </summary>
    /// <param name="writer">Deletes the entry; with none (as in a test host), nothing is done.</param>
    /// <param name="store">Lists the saved profiles that may still refer to the entry.</param>
    /// <param name="previous">The credential the profile had before the change.</param>
    /// <param name="logger">Where a failure is logged; the app's log if not given.</param>
    internal static async Task ReleaseAsync(
        ICredentialWriter? writer, IProfileStore store, CredentialReference? previous, ILogger? logger = null)
    {
        var key = OwnedKey(previous);
        if (key is null || writer is null) return;

        try
        {
            var profiles = await store.GetAllAsync().ConfigureAwait(false);
            if (profiles is not null && profiles.Any(p => OwnedKey(p.Credential) == key))
                return;

            await writer.DeleteAsync(key).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            (logger ?? AppLogger())?.LogWarning(ex,
                "Couldn't remove the OS keychain entry {Key} that a changed or deleted credential left behind.", key);
        }
    }

    private static ILogger? AppLogger() =>
        (App.Services?.GetService(typeof(ILoggerFactory)) as ILoggerFactory)?.CreateLogger(typeof(OsKeychainCleanup));
}
