namespace PolyTerm.Engine;

/// <summary>
/// Why a vault couldn't supply a connection's credential (issue #490). Each vault throws the ones that fit it, and its
/// definition in the app says what to do about them (issue #645).
/// </summary>
public enum VaultProblem
{
    /// <summary>The vault app, or the database in it, is locked or not open.</summary>
    Locked,
    /// <summary>PolyTerm isn't logged in to the vault.</summary>
    LoggedOut,
    /// <summary>PolyTerm hasn't been paired with the vault app.</summary>
    NotPaired,
    /// <summary>The vault app answered but turned down the saved pairing, for example because it was revoked there.</summary>
    PairingRejected,
    /// <summary>Nothing answered: the vault app isn't running, what PolyTerm talks to in it isn't installed, or the vault server couldn't be reached or answered with an error.</summary>
    NotRunning,
}

/// <summary>
/// A credential couldn't be resolved because its vault isn't usable right now, as opposed to the item being
/// missing or unreadable (issue #490). <see cref="Exception.Message"/> is written to be shown to the user; act on
/// <see cref="Problem"/>, not on the text. An <see cref="InvalidOperationException"/>, which is what these failures
/// were before they had a type of their own.
/// </summary>
public sealed class VaultUnavailableException : InvalidOperationException
{
    public VaultProblem Problem { get; }

    /// <param name="problem">What's wrong with the vault.</param>
    /// <param name="message">What to tell the user.</param>
    /// <param name="innerException">The underlying error, kept for the log.</param>
    public VaultUnavailableException(VaultProblem problem, string message, Exception? innerException = null)
        : base(message, innerException) => Problem = problem;
}
