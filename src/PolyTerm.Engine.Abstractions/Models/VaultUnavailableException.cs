namespace PolyTerm.Engine;

/// <summary>Why a vault couldn't supply a connection's credential (issue #490).</summary>
public enum VaultProblem
{
    /// <summary>Bitwarden is logged in but locked: the master password unlocks it.</summary>
    BitwardenLocked,
    /// <summary>Bitwarden isn't logged in.</summary>
    BitwardenLoggedOut,
    /// <summary>PolyTerm hasn't been paired with KeePassRPC.</summary>
    KeePassNotPaired,
    /// <summary>KeePassRPC answered but turned down the saved pairing, for example because it was revoked in KeePass.</summary>
    KeePassPairingRejected,
    /// <summary>Nothing answered on the KeePassRPC port: KeePass isn't running, or KeePassRPC isn't installed.</summary>
    KeePassNotRunning,
    /// <summary>KeePass answered, but has no open database: none is open, or it's locked.</summary>
    KeePassDatabaseLocked,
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
