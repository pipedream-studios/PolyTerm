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
/// Which username an RDP session signs in with (issue #347), seen from the server's end: the client's
/// first packet carries it, unencrypted, in a routing cookie (<c>Cookie: mstshash=name</c>, MS-RDPBCGR
/// 2.2.1.1). A stand-in server on loopback reads that and hangs up. No RDP host needed.
/// </summary>
public sealed class RdpLoginUsernameTests
{
    private sealed class AlwaysTrustHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            Task.FromResult(HostKeyDecision.Trust);
    }

    // Short names: the cookie only holds the first few characters of a username.
    [Theory]
    [InlineData("prof", "cred", "prof")]
    [InlineData("prof", null, "prof")]
    [InlineData(null, "cred", "cred")]
    [InlineData("", "cred", "cred")]
    public async Task ConnectAsync_SendsTheProfilesUsername_ThenTheCredentials(
        string? profileUsername, string? credentialUsername, string expected)
    {
        if (!NativeMethods.TryLoadLibrary())
            Assert.Skip("The native RDP shim isn't built for this platform (see native/PolyTerm-rdp-shim).");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var firstPacket = ReadFirstPacketAsync(listener, timeout.Token);

        var settings = new Dictionary<string, JsonElement>();
        if (profileUsername is not null) settings["username"] = JsonSerializer.SerializeToElement(profileUsername);
        using var credential = new CredentialMaterial { Username = credentialUsername, Secret = "not-a-real-password"u8.ToArray() };
        await using var session = new RdpFreerdpProtocolDescriptor(NullLoggerFactory.Instance).CreateSession(new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile
            {
                Name = "rdp-username-test",
                ProtocolId = "rdp",
                Host = IPAddress.Loopback.ToString(),
                Port = ((IPEndPoint)listener.LocalEndpoint).Port,
                Settings = settings,
            },
            Credential = credential,
            HostKeyPolicy = new AlwaysTrustHostKeyPolicy(),
        });

        var connect = () => session.ConnectAsync(timeout.Token);
        // The stand-in hangs up once it has what it needs.
        var connecting = connect.Should().ThrowAsync<InvalidOperationException>();

        var request = Encoding.Latin1.GetString(await firstPacket);
        await connecting;

        request.Should().Contain($"mstshash={expected}\r\n");
        session.LoginUsername.Should().Be(expected);
    }

    /// <summary>The X.224 Connection Request: a TPKT packet whose header ends in its total length.</summary>
    private static async Task<byte[]> ReadFirstPacketAsync(TcpListener listener, CancellationToken ct)
    {
        using var client = await listener.AcceptTcpClientAsync(ct);
        var stream = client.GetStream();
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct);
        var body = new byte[((header[2] << 8) | header[3]) - header.Length];
        await stream.ReadExactlyAsync(body, ct);
        // Before hanging up, so that FreeRDP's retry is refused rather than left waiting.
        listener.Stop();
        return body;
    }
}
