namespace PolyTerm.Engine;

/// <summary>Why a connect failed, where the login or the account is the reason.</summary>
public enum CredentialFailure
{
    /// <summary>The server wants a username and password, and there weren't any to give it.</summary>
    Missing,
    /// <summary>The server turned down the username or password. It doesn't say which.</summary>
    Rejected,
    PasswordExpired,
    PasswordMustChange,
    AccountDisabled,
    AccountLockedOut,
    AccountExpired,
}

/// <summary>
/// A connect that failed over the login or the account. <see cref="Exception.Message"/> is written to
/// be shown to the user; act on <see cref="Failure"/>, not on the text.
/// </summary>
public sealed class CredentialFailureException : Exception
{
    public CredentialFailure Failure { get; }

    /// <summary>The username the connect tried, wherever it came from. Null if it had none.</summary>
    public string? Username { get; init; }

    /// <summary>The domain the connect tried. Null if it had none.</summary>
    public string? Domain { get; init; }

    /// <summary>True when the protocol authenticates with a password only and has no username (for example classic VNC; issue #556).</summary>
    public bool PasswordOnly { get; init; }

    /// <summary>Whether the protocol has a domain field to offer in the login dialog (true for RDP, false for SSH and VNC).</summary>
    public bool SupportsDomain { get; init; } = true;

    /// <param name="failure">Why the connect failed; it also decides the message.</param>
    /// <param name="innerException">The protocol library's own error, kept for the log.</param>
    /// <param name="passwordOnly">True for password-only protocols such as classic VNC, which have no username.</param>
    /// <param name="message">Replaces the usual message for <paramref name="failure"/> where there's more to say.</param>
    public CredentialFailureException(CredentialFailure failure, Exception? innerException = null, bool passwordOnly = false,
        string? message = null)
        : base(message ?? MessageFor(failure, passwordOnly), innerException)
    {
        Failure = failure;
        PasswordOnly = passwordOnly;
        if (passwordOnly) SupportsDomain = false;
    }

    private static string MessageFor(CredentialFailure failure, bool passwordOnly) => (failure, passwordOnly) switch
    {
        (CredentialFailure.Missing, true) => "The server needs a password before it will connect.",
        (CredentialFailure.Rejected, true) => "The server rejected the password.",
        (CredentialFailure.Missing, false) => "The server needs a username and password before it will connect.",
        (CredentialFailure.Rejected, false) => "The server rejected the username or password.",
        (CredentialFailure.PasswordExpired, _) => "The password for this account has expired and must be changed.",
        (CredentialFailure.PasswordMustChange, _) => "The password for this account must be changed before it can sign in.",
        (CredentialFailure.AccountDisabled, _) => "This account is disabled.",
        (CredentialFailure.AccountLockedOut, _) => "This account is locked out.",
        (CredentialFailure.AccountExpired, _) => "This account has expired.",
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };
}
