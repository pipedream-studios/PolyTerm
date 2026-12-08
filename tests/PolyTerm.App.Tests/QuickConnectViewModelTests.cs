using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Multi-protocol Quick Connect parsing and validation (issue #555).</summary>
public sealed class QuickConnectViewModelTests
{
    private static string? Setting(PolyTerm.Engine.ConnectionProfile profile, string key) =>
        profile.Settings.TryGetValue(key, out var v) ? v.GetString() : null;

    [Theory]
    [InlineData("example.com", "ssh", "example.com", 22, null, null, "example.com")]
    [InlineData("alice@example.com", "ssh", "example.com", 22, "alice", null, "alice@example.com")]
    [InlineData("example.com:2222", "ssh", "example.com", 2222, null, null, "example.com:2222")]
    [InlineData("alice@example.com:2222", "ssh", "example.com", 2222, "alice", null, "alice@example.com:2222")]
    [InlineData("ssh://alice@example.com:2222", "ssh", "example.com", 2222, "alice", null, "alice@example.com:2222")]
    [InlineData("SSH://example.com/", "ssh", "example.com", 22, null, null, "example.com")]
    [InlineData("[::1]", "ssh", "::1", 22, null, null, "[::1]")]
    [InlineData("alice@[::1]:2222", "ssh", "::1", 2222, "alice", null, "alice@[::1]:2222")]
    [InlineData("rdp://192.0.2.10", "rdp", "192.0.2.10", 3389, null, null, "192.0.2.10")]
    [InlineData("RDP://192.0.2.10:3390/", "rdp", "192.0.2.10", 3390, null, null, "192.0.2.10:3390")]
    [InlineData("rdp://alice@192.0.2.11", "rdp", "192.0.2.11", 3389, "alice", null, "alice@192.0.2.11")]
    [InlineData(@"rdp://CORP\alice@192.0.2.11:3390", "rdp", "192.0.2.11", 3390, "alice", "CORP", @"CORP\alice@192.0.2.11:3390")]
    [InlineData("rdp://alice@corp.local@192.0.2.11", "rdp", "192.0.2.11", 3389, "alice@corp.local", null, "alice@corp.local@192.0.2.11")]
    [InlineData("vnc://192.0.2.10", "vnc", "192.0.2.10", 5900, null, null, "192.0.2.10")]
    [InlineData("vnc://192.0.2.10:5901", "vnc", "192.0.2.10", 5901, null, null, "192.0.2.10:5901")]
    [InlineData("telnet://switch.local", "telnet", "switch.local", 23, null, null, "switch.local")]
    [InlineData("telnet://switch.local:2323", "telnet", "switch.local", 2323, null, null, "switch.local:2323")]
    [InlineData("rlogin://bob@oldbox", "rlogin", "oldbox", 513, "bob", null, "bob@oldbox")]
    [InlineData("rlogin://oldbox:514", "rlogin", "oldbox", 514, null, null, "oldbox:514")]
    [InlineData("raw://192.0.2.10:9100", "raw", "192.0.2.10", 9100, null, null, "192.0.2.10:9100")]
    public void Parse_HostBasedSchemes_BuildsExpectedProfile(
        string input, string protocolId, string host, int port, string? username, string? domain, string label)
    {
        var result = QuickConnectViewModel.Parse(input);

        result.IsSuccess.Should().BeTrue();
        result.Error.Should().BeNull();
        var profile = result.Profile!;
        profile.ProtocolId.Should().Be(protocolId);
        profile.Host.Should().Be(host);
        profile.Port.Should().Be(port);
        profile.Name.Should().Be(label);
        Setting(profile, "username").Should().Be(username);
        Setting(profile, "domain").Should().Be(domain);
    }

    [Theory]
    [InlineData("http://router.local", "http", 80, "router.local")]
    [InlineData("https://example.com:8443/app/status?token=secret", "https", 8443, "example.com:8443/app/status")]
    [InlineData("HTTPS://example.com/", "https", 443, "example.com")]
    public void Parse_WebSchemes_PreservesFullUrl_AndOmitsQueryFromLabel(
        string input, string protocolId, int port, string expectedLabel)
    {
        var result = QuickConnectViewModel.Parse(input);

        result.IsSuccess.Should().BeTrue();
        result.Error.Should().BeNull();
        var profile = result.Profile!;
        profile.ProtocolId.Should().Be(protocolId);
        profile.Host.Should().Be(input);
        profile.Port.Should().Be(port);
        profile.Name.Should().Be(expectedLabel);
    }

    [Theory]
    [InlineData("ftp://192.0.2.10", "Unsupported protocol 'ftp://'")]
    [InlineData("smb://nas.local", "Unsupported protocol 'smb://'")]
    [InlineData("serial://COM3", "Serial connections aren't host-based")]
    [InlineData("raw://192.0.2.10", "Raw TCP requires a port")]
    [InlineData("vnc://alice@192.0.2.10", "'vnc://' doesn't take a username")]
    [InlineData("telnet://alice@switch.local", "'telnet://' doesn't take a username")]
    [InlineData("raw://alice@192.0.2.10:9000", "'raw://' doesn't take a username")]
    [InlineData("192.0.2.10:0", "Invalid port number")]
    [InlineData("192.0.2.10:70000", "Invalid port number")]
    [InlineData("192.0.2.10:abc", "Invalid port number")]
    [InlineData("::1", "Enclose IPv6 addresses in brackets")]
    [InlineData("rdp://", "Could not parse a host")]
    [InlineData("ssh://host/path/extra", "Could not parse a host")]
    public void Parse_InvalidOrUnsupportedInput_ReturnsClearError(string input, string expectedMessagePart)
    {
        var result = QuickConnectViewModel.Parse(input);

        result.IsSuccess.Should().BeFalse();
        result.Profile.Should().BeNull();
        result.Error.Should().Contain(expectedMessagePart);
    }

    [Theory]
    [InlineData("alice:supersecret@192.0.2.10")]
    [InlineData("ssh://alice:supersecret@192.0.2.10")]
    [InlineData("rdp://alice:supersecret@192.0.2.10")]
    [InlineData("https://alice:supersecret@example.com")]
    public void Parse_EmbeddedPassword_IsRejectedWithoutEchoingThePassword(string input)
    {
        var result = QuickConnectViewModel.Parse(input);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("Passwords can't be entered in Quick Connect");
        result.Error.Should().NotContain("supersecret");
    }

    [Fact]
    public void ViewModel_ValidatesOnSubmit_NotWhileTypingPartialAddresses()
    {
        var vm = new QuickConnectViewModel();
        vm.HasValidationError.Should().BeFalse("blank input shows no error");
        vm.ConnectCommand.CanExecute(null).Should().BeFalse();

        // Typing a scheme character by character must not flash errors or jump the dialog height.
        foreach (var partial in new[] { "rdp:", "rdp:/", "rdp://" })
        {
            vm.Input = partial;
            vm.HasValidationError.Should().BeFalse("no error should show while typing '{0}'", partial);
            vm.ConnectCommand.CanExecute(null).Should().BeTrue();
        }

        vm.Input = "ftp://192.0.2.10";
        vm.HasValidationError.Should().BeFalse("error appears only when submitted");
        vm.ConnectCommand.Execute(null);
        vm.Confirmed.Should().BeFalse();
        vm.HasValidationError.Should().BeTrue();
        vm.ValidationError.Should().Contain("Unsupported protocol 'ftp://'");

        vm.Input = "rdp://192.0.2.10";
        vm.HasValidationError.Should().BeFalse("editing clears the previous error");

        vm.ConnectCommand.Execute(null);
        vm.Confirmed.Should().BeTrue();
        vm.HasValidationError.Should().BeFalse();
        vm.ParsedProfile!.ProtocolId.Should().Be("rdp");
    }
}
