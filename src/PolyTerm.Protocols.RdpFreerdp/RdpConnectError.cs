using PolyTerm.Engine;

namespace PolyTerm.Protocols.RdpFreerdp;

/// <summary>Turns what the shim reports about a failed connect into the exception to throw.</summary>
internal static class RdpConnectError
{
    /// <summary>
    /// <paramref name="errorCode"/> is <c>freerdp_get_last_error</c>'s: FreeRDP's connect error class (2)
    /// above an <c>ERRCONNECT_*</c> value from its <c>error.h</c>.
    /// </summary>
    /// <param name="message">The shim's own description, with FreeRDP's text and the code.</param>
    /// <param name="errorCode">The code described above; 0 if there isn't one.</param>
    /// <param name="credentialsMissing">
    /// The shim had no credentials to give when FreeRDP asked. FreeRDP reports that as "connection
    /// cancelled", the same as an ordinary abort, so the code alone can't tell.
    /// </param>
    /// <param name="username">The username the connect tried, to go with a credential failure.</param>
    /// <param name="domain">The domain it tried, likewise.</param>
    public static Exception ToException(string? message, uint errorCode, bool credentialsMissing,
        string? username = null, string? domain = null)
    {
        var text = message ?? "RDP connection failed.";
        // SECURITY_NEGO_CONNECT_FAILED. One cause is PolyTerm's own doing, so FreeRDP's text isn't enough.
        if (errorCode == 0x0002000C)
            text += " PolyTerm doesn't use legacy standard RDP security, which has no certificate it can check: " +
                    "a server that offers nothing else has to have TLS turned on.";
        var freerdpError = new InvalidOperationException(text);
        CredentialFailure? failure = credentialsMissing ? CredentialFailure.Missing : errorCode switch
        {
            // LOGON_FAILURE, WRONG_PASSWORD. A Windows host answers a wrong password with the first
            // whatever state the account is in, apart from locked out, and only names that state to
            // someone with the right password.
            0x00020014 or 0x00020015 => CredentialFailure.Rejected,
            0x0002000E => CredentialFailure.PasswordExpired,
            0x00020013 => CredentialFailure.PasswordMustChange,
            0x00020012 => CredentialFailure.AccountDisabled,
            0x00020018 => CredentialFailure.AccountLockedOut,
            0x00020019 => CredentialFailure.AccountExpired,
            // Everything else keeps FreeRDP's own text, PASSWORD_CERTAINLY_EXPIRED (0x0002000F) too:
            // FreeRDP only guesses that from a TLS error that gave no reason.
            _ => null,
        };
        return failure is { } known
            ? new CredentialFailureException(known, freerdpError) { Username = NullIfBlank(username), Domain = NullIfBlank(domain) }
            : freerdpError;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
