namespace PolyTerm.Engine;

public interface ICredentialWriter
{
    /// <summary>
    /// Stores a password credential in the OS keychain and returns a reference to it.
    /// The key must be unique per profile (e.g. "PolyTerm/{profileId}").
    /// </summary>
    Task<CredentialReference> WriteAsync(string key, string username, string password, CancellationToken ct = default);

    /// <summary>
    /// Removes the entry stored under <paramref name="key"/> by <see cref="WriteAsync"/>. Idempotent: a key
    /// with no entry isn't an error. Callers have to make sure nothing else still refers to the key.
    /// </summary>
    Task DeleteAsync(string key, CancellationToken ct = default);
}
