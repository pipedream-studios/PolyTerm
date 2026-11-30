using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>What the shim reports for a failed connect, and the error it becomes (issue #410). Needs no shim.</summary>
public sealed class RdpConnectErrorTests
{
    private const string ShimMessage = "freerdp_connect failed: Some FreeRDP text. (0x00020000)";

    [Fact]
    public void MissingCredentials_SaysTheServerNeedsThem()
    {
        var error = RdpConnectError.ToException(ShimMessage, 0x0002000B, credentialsMissing: true);

        error.Should().BeOfType<CredentialFailureException>().Which.Failure.Should().Be(CredentialFailure.Missing);
        error.Message.Should().Be("The server needs a username and password before it will connect.");
    }

    [Fact]
    public void RejectedLogin_SaysTheServerRejectedIt()
    {
        var error = RdpConnectError.ToException(ShimMessage, 0x00020014, credentialsMissing: false);

        error.Should().BeOfType<CredentialFailureException>().Which.Failure.Should().Be(CredentialFailure.Rejected);
        error.Message.Should().Be("The server rejected the username or password.");
    }

    [Theory]
    [InlineData(0x00020014u, CredentialFailure.Rejected)]
    [InlineData(0x00020015u, CredentialFailure.Rejected)]
    [InlineData(0x0002000Eu, CredentialFailure.PasswordExpired)]
    [InlineData(0x00020013u, CredentialFailure.PasswordMustChange)]
    [InlineData(0x00020012u, CredentialFailure.AccountDisabled)]
    [InlineData(0x00020018u, CredentialFailure.AccountLockedOut)]
    [InlineData(0x00020019u, CredentialFailure.AccountExpired)]
    public void CredentialAndAccountCodes_HaveTheirOwnFailureAndKeepFreeRdpsTextForTheLog(
        uint errorCode, CredentialFailure expected)
    {
        var error = RdpConnectError.ToException(ShimMessage, errorCode, credentialsMissing: false);

        error.Should().BeOfType<CredentialFailureException>().Which.Failure.Should().Be(expected);
        error.InnerException!.Message.Should().Be(ShimMessage);
    }

    [Fact]
    public void EveryFailure_HasItsOwnMessage()
    {
        var messages = Enum.GetValues<CredentialFailure>().Select(f => new CredentialFailureException(f).Message);

        messages.Should().OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData(0x0002000Bu)] // CONNECT_CANCELLED without the shim's signal: an ordinary abort
    [InlineData(0x00020009u)] // AUTHENTICATION_FAILED
    [InlineData(0x0002000Du)] // CONNECT_TRANSPORT_FAILED
    [InlineData(0x0002000Fu)] // PASSWORD_CERTAINLY_EXPIRED
    [InlineData(0x00020016u)] // ACCESS_DENIED
    [InlineData(0x00000014u)] // 0x14 in another error class
    [InlineData(0u)]
    public void OtherFailures_ReadAsFreeRdpReportsThem(uint errorCode)
    {
        var error = RdpConnectError.ToException(ShimMessage, errorCode, credentialsMissing: false);

        error.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be(ShimMessage);
    }

    /// <summary>One cause is that PolyTerm turns legacy standard RDP security off (issue #350).</summary>
    [Fact]
    public void NegotiationFailure_SaysLegacySecurityIsNotUsed()
    {
        var error = RdpConnectError.ToException(ShimMessage, 0x0002000C, credentialsMissing: false);

        error.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .StartWith(ShimMessage).And.Contain("legacy standard RDP security");
    }

    [Fact]
    public void NoMessageFromTheShim_StillSaysTheConnectionFailed()
    {
        var error = RdpConnectError.ToException(message: null, 0, credentialsMissing: false);

        error.Message.Should().Be("RDP connection failed.");
    }

    /// <summary>The login dialog pre-fills these (issue #412). The shim is given empty strings for none.</summary>
    [Theory]
    [InlineData("bob", "CORP", "bob", "CORP")]
    [InlineData("", "", null, null)]
    [InlineData("bob", null, "bob", null)]
    public void CredentialFailures_CarryWhatWasTried(string username, string? domain, string? expectedUsername, string? expectedDomain)
    {
        var error = RdpConnectError.ToException(ShimMessage, 0x00020014, credentialsMissing: false, username, domain);

        var failure = error.Should().BeOfType<CredentialFailureException>().Subject;
        failure.Username.Should().Be(expectedUsername);
        failure.Domain.Should().Be(expectedDomain);
    }
}
