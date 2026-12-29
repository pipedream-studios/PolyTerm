using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// The keyboard layout announced to the server (issue #447): none unless the profile is in Scancode mode
/// and names one.
/// </summary>
public sealed class RdpKeyboardLayoutTests
{
    [Theory]
    [InlineData("{}", 0u)]
    [InlineData("""{ "keyboardMode": "scancode" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x0807" }""", 0x0807u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0X040c" }""", 0x040Cu)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x00010409" }""", 0x00010409u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0807" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x123456789" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "german" }""", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": 2055 }""", 0u)]
    [InlineData("""{ "keyboardMode": "unicode", "keyboardLayout": "0x0807" }""", 0u)]
    [InlineData("""{ "keyboardLayout": "0x0807" }""", 0u)]
    public void FromSettings_ReadsTheLayout_OnlyInScancodeMode(string settingsJson, uint expected)
    {
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!;

        RdpKeyboardLayout.FromSettings(settings).Should().Be(expected);
    }

    /// <summary>Seen from the server's end, so it covers the native shim and FreeRDP too.</summary>
    [Theory]
    [InlineData("{}", 0u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x0807" }""", 0x0807u)]
    [InlineData("""{ "keyboardMode": "scancode", "keyboardLayout": "0x00010409" }""", 0x00010409u)]
    [InlineData("""{ "keyboardMode": "unicode", "keyboardLayout": "0x0807" }""", 0u)]
    public async Task TheServerIsToldTheProfilesLayout(string settingsJson, uint expected)
    {
        RdpStandInServer.SkipIfNoShim();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var connectInitial = RdpStandInServer.ReadConnectInitialAsync(listener, timeout.Token);

        using var credential = new CredentialMaterial { Username = "user", Secret = "not-a-real-password"u8.ToArray() };
        await using var session = new RdpFreerdpProtocolDescriptor(NullLoggerFactory.Instance).CreateSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "rdp-keyboard-layout-test",
                ProtocolId = "rdp",
                Host = IPAddress.Loopback.ToString(),
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!,
            },
            Credential = credential,
            HostKeyPolicy = RdpStandInServer.TrustAny,
        });

        var connect = () => session.ConnectAsync(timeout.Token);
        // The stand-in hangs up once it has what it needs.
        var connecting = connect.Should().ThrowAsync<InvalidOperationException>();
        var packet = await connectInitial;
        await connecting;

        ReadKeyboardLayout(packet).Should().Be(expected);
    }

    /// <summary>
    /// The keyboardLayout field of the client core data (TS_UD_CS_CORE), found by the block's type
    /// (0xC001) followed by the desktop size every session asks for.
    /// </summary>
    private static uint ReadKeyboardLayout(ReadOnlySpan<byte> packet)
    {
        for (var i = 0; i + 20 <= packet.Length; i++)
        {
            var block = packet[i..];
            if (BinaryPrimitives.ReadUInt16LittleEndian(block) == 0xC001
                && BinaryPrimitives.ReadUInt16LittleEndian(block[8..]) == RdpFreerdpSession.DefaultWidth
                && BinaryPrimitives.ReadUInt16LittleEndian(block[10..]) == RdpFreerdpSession.DefaultHeight)
                return BinaryPrimitives.ReadUInt32LittleEndian(block[16..]);
        }

        throw new InvalidOperationException("No client core data in the packet.");
    }
}
