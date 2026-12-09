using MarcusW.VncClient;
using MarcusW.VncClient.Protocol.SecurityTypes;
using MarcusW.VncClient.Security;
using PolyTerm.Engine;

namespace PolyTerm.Protocols.Vnc;

/// <summary>
/// Supplies the classic RFB "VNC Authentication" password when the library asks for it. Standard VNC
/// auth is password-only (no username concept, unlike SSH/RDP) — MarcusW.VncClient 1.0.0-alpha4 ships
/// only <c>NoneSecurityType</c> and <c>VncAuthenticationSecurityType</c>, so <see cref="PasswordAuthenticationInput"/>
/// is the only authentication input type it can request.
/// <para/>
/// When no password was supplied (<c>null</c>), asking for one raises
/// <see cref="CredentialFailureException"/> (<see cref="CredentialFailure.Missing"/>) immediately rather
/// than sending an empty password to the server (issue #556). Servers that negotiate "None" never call
/// this handler and connect without a password.
/// </summary>
internal sealed class PasswordAuthenticationHandler : IAuthenticationHandler
{
    private readonly string? _password;

    /// <summary>True once the server negotiated VNC Authentication and asked this handler for a password.</summary>
    public bool PasswordRequested { get; private set; }

    public PasswordAuthenticationHandler(string? password) => _password = password;

    public Task<TInput> ProvideAuthenticationInputAsync<TInput>(RfbConnection connection, ISecurityType securityType,
        IAuthenticationInputRequest<TInput> request) where TInput : class, IAuthenticationInput
    {
        if (typeof(TInput) == typeof(PasswordAuthenticationInput))
        {
            PasswordRequested = true;
            if (_password is null)
                throw new CredentialFailureException(CredentialFailure.Missing, passwordOnly: true);

            return Task.FromResult((TInput)(object)new PasswordAuthenticationInput(_password));
        }

        throw new NotSupportedException($"Authentication input type '{typeof(TInput).Name}' is not supported.");
    }
}
