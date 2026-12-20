namespace PolyTerm.Engine;

/// <summary>
/// A credential provider this run can't have, such as a vault that isn't offered on this platform (issue #503).
/// Registering one gives a connection that still uses it <paramref name="Reason"/> as its error, instead of the
/// provider's ID.
/// </summary>
/// <param name="ProviderId">The <see cref="CredentialReference.ProviderId"/> saved on such connections.</param>
/// <param name="Reason">Why it can't be used and what to do, in words for the user.</param>
public sealed record UnavailableCredentialProvider(string ProviderId, string Reason);
