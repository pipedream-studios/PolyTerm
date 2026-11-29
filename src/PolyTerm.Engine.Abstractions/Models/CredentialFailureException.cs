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

    /// <param name="failure">Why the connect failed; it also decides the message.</param>
    /// <param name="innerException">The protocol library's own error, kept for the log.</param>
    public CredentialFailureException(CredentialFailure failure, Exception? innerException = null)
        : base(MessageFor(failure), innerException) => Failure = failure;

    private static string MessageFor(CredentialFailure failure) => failure switch
    {
        CredentialFailure.Missing => "The server needs a username and password before it will connect.",
        CredentialFailure.Rejected => "The server rejected the username or password.",
        CredentialFailure.PasswordExpired => "The password for this account has expired and must be changed.",
        CredentialFailure.PasswordMustChange => "The password for this account must be changed before it can sign in.",
        CredentialFailure.AccountDisabled => "This account is disabled.",
        CredentialFailure.AccountLockedOut => "This account is locked out.",
        CredentialFailure.AccountExpired => "This account has expired.",
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null),
    };
}
