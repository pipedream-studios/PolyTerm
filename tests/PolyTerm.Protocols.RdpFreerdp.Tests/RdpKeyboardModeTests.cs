using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// Per-connection RDP keyboard input mode (issue #402): defaults to Unicode, switches to Scancode when
/// <c>keyboardMode</c> is <c>"scancode"</c>, and exposes that choice on the session's framebuffer channel.
/// </summary>
public sealed class RdpKeyboardModeTests
{
    [Theory]
    [InlineData("{}", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": "unicode" }""", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": "Unicode" }""", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": "scancode" }""", FramebufferKeyboardMode.Scancode)]
    [InlineData("""{ "keyboardMode": "SCANCODE" }""", FramebufferKeyboardMode.Scancode)]
    [InlineData("""{ "keyboardMode": "unknown" }""", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": "" }""", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": true }""", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": 1 }""", FramebufferKeyboardMode.Unicode)]
    public void FromSettings_ParsesKeyboardMode_AndDefaultsToUnicode(string settingsJson, FramebufferKeyboardMode expected)
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!;

        RdpKeyboardMode.FromSettings(settings).Should().Be(expected);
    }

    [Theory]
    [InlineData("{}", FramebufferKeyboardMode.Unicode)]
    [InlineData("""{ "keyboardMode": "scancode" }""", FramebufferKeyboardMode.Scancode)]
    public async Task ConnectAsync_ExposesTheProfilesKeyboardModeOnTheChannel(
        string settingsJson, FramebufferKeyboardMode expected)
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!;
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "rdp-keyboard-mode-test",
                ProtocolId = "rdp",
                Host = "127.0.0.1",
                Settings = settings,
            },
            HostKeyPolicy = RdpStandInServer.TrustAny,
        };

        await using var session = new RdpFreerdpSession(ctx, NullLoggerFactory.Instance,
            static (_, _, _, _, _, _, _, _, _, _, _, _) => Task.CompletedTask);

        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.Framebuffer.Should().NotBeNull();
        session.Framebuffer!.KeyboardMode.Should().Be(expected);
    }
}
