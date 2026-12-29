using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// That a profile's "Share clipboard" setting (issue #390) reaches FreeRDP, seen from the server's end:
/// a stand-in server on loopback picks TLS, reads the client's list of channels, then hangs up. No RDP
/// host needed.
/// </summary>
public sealed class RdpShareClipboardTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{ "shareClipboard": false }""", false)]
    public async Task TheClipboardChannelIsRequestedOnlyWhenSharingIsOn(string settingsJson, bool expected)
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var channelList = RdpStandInServer.ReadConnectInitialAsync(listener, timeout.Token);

        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!;
        // A drive share, so there's always one channel whose presence proves the list was read.
        settings["driveShares"] = JsonSerializer.SerializeToElement(new[] { new { name = "tmp", path = Path.GetTempPath() } });

        using var credential = new CredentialMaterial { Username = "user", Secret = "not-a-real-password"u8.ToArray() };
        await using var session = new RdpFreerdpProtocolDescriptor(NullLoggerFactory.Instance).CreateSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "rdp-share-clipboard-test",
                ProtocolId = "rdp",
                Host = IPAddress.Loopback.ToString(),
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                Settings = settings,
            },
            Credential = credential,
            HostKeyPolicy = RdpStandInServer.TrustAny,
        });

        var connect = () => session.ConnectAsync(timeout.Token);
        // The stand-in hangs up once it has what it needs.
        var connecting = connect.Should().ThrowAsync<InvalidOperationException>();

        var names = Encoding.Latin1.GetString(await channelList);
        await connecting;

        names.Should().Contain("rdpdr\0");
        names.Contains("cliprdr\0", StringComparison.Ordinal).Should().Be(expected);
    }

    /// <summary>The app only reads the local clipboard for a channel that says it shares it (issue #391).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheChannelSaysWhetherItSharesTheClipboard(bool shareClipboard)
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        // A port that was free a moment ago, so the connection is refused.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Dispose();

        using var channel = new RdpFreerdpFramebufferChannel();
        var connect = () => channel.ConnectAsync(IPAddress.Loopback.ToString(), port, "user", "not-a-real-password",
            null, 1024, 768, [], shareClipboard, RdpStandInServer.TrustAny, TestContext.Current.CancellationToken);
        await connect.Should().ThrowAsync<InvalidOperationException>();

        channel.SharesClipboard.Should().Be(shareClipboard);
    }
}
