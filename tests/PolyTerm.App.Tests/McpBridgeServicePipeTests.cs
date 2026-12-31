using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Talks to a real <see cref="McpBridgeService"/> over a real named pipe, because a mock would miss what an
/// operating system's pipes do: with a byte order mark in either side's encoding, the first write blocks for
/// good. Each test has its own pipe name, so it can't meet a running app. Every request reads
/// <c>App.Settings.McpMaxCallsPerMinute</c>, hence the <c>AppSettings</c> collection
/// (<see cref="AppSettingsTestCollection"/>).
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServicePipeTests
{
    [Fact]
    public async Task RoundTrip_CompletesWithoutHanging()
    {
        // Short prefix + truncated GUID (not the full 32 hex chars) - macOS CI runners now use a
        // $TMPDIR long enough that 'CoreFxPipe_polyterm-test-<32 hex chars>' pushed the full Unix
        // domain socket path past .NET's 104-byte UnixDomainSocketEndPoint limit, failing with
        // ArgumentOutOfRangeException before the pipe ever connected - confirmed the hard way in CI.
        var pipeName = $"pt-{Guid.NewGuid():N}"[..15];

        var sessions = Mock.Of<ISessionManager>();
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ConnectionProfile>());

        await using var service = new McpBridgeService(sessions, profiles.Object, Mock.Of<IApprovalGate>(), NullLogger<McpBridgeService>.Instance, pipeName);
        service.Start();

        // Give the pipe server a moment to reach WaitForConnectionAsync.
        await Task.Delay(200, TestContext.Current.CancellationToken);

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(cts.Token);

        var noBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var reader = new StreamReader(client, noBomUtf8, leaveOpen: true);
        var writer = new StreamWriter(client, noBomUtf8, leaveOpen: true) { AutoFlush = true };

        var request = JsonSerializer.Serialize(new { id = 1, method = "connection_list", @params = (object?)null });

        // The actual regression check: this used to hang forever (this Task.WhenAny is the safety
        // net that turns "test hangs forever" into "test fails with a clear message" if it ever
        // regresses, rather than blocking the whole test run).
        var writeTask = writer.WriteLineAsync(request);
        var writeCompleted = await Task.WhenAny(writeTask, Task.Delay(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken));
        writeCompleted.Should().Be(writeTask, "writing a request to the pipe should never hang");

        var readTask = reader.ReadLineAsync(TestContext.Current.CancellationToken).AsTask();
        var readCompleted = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken));
        readCompleted.Should().Be(readTask, "reading the response from the pipe should never hang");

        var responseLine = await (Task<string?>)readTask;
        responseLine.Should().NotBeNull();

        using var doc = JsonDocument.Parse(responseLine!);
        doc.RootElement.GetProperty("id").GetInt32().Should().Be(1);
        doc.RootElement.GetProperty("result").GetProperty("connections").GetArrayLength().Should().Be(0);

    }

    /// <summary>
    /// Holds the first client's connection open and idle while a second connects with a short timeout, which
    /// only works if a second pipe instance is listening. Overlapping quick round trips would prove nothing:
    /// they pass with a single accept loop too.
    /// </summary>
    [Fact]
    public async Task MultipleClients_CanBeConnectedSimultaneously()
    {
        // Short prefix + truncated GUID (not the full 32 hex chars) - macOS CI runners now use a
        // $TMPDIR long enough that 'CoreFxPipe_polyterm-test-<32 hex chars>' pushed the full Unix
        // domain socket path past .NET's 104-byte UnixDomainSocketEndPoint limit, failing with
        // ArgumentOutOfRangeException before the pipe ever connected - confirmed the hard way in CI.
        var pipeName = $"pt-{Guid.NewGuid():N}"[..15];

        var sessions = Mock.Of<ISessionManager>();
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ConnectionProfile>());

        await using var service = new McpBridgeService(sessions, profiles.Object, Mock.Of<IApprovalGate>(), NullLogger<McpBridgeService>.Instance, pipeName);
        service.Start();

        await Task.Delay(200, TestContext.Current.CancellationToken);

        using var clientA = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var ctsA = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await clientA.ConnectAsync(ctsA.Token);
        clientA.IsConnected.Should().BeTrue("client A should be connected and left open, deliberately not disconnecting");

        using var clientB = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var ctsB = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Func<Task> connectB = async () => await clientB.ConnectAsync(ctsB.Token);

        await connectB.Should().NotThrowAsync(
            "a second server pipe instance should already be listening while client A is still connected, " +
            "not only after it disconnects");

        var noBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        // Now that both are confirmed connected simultaneously, exercise a real round trip on each.
        async Task<int> RoundTrip(NamedPipeClientStream client, int id)
        {
            var reader = new StreamReader(client, noBomUtf8, leaveOpen: true);
            var writer = new StreamWriter(client, noBomUtf8, leaveOpen: true) { AutoFlush = true };
            await writer.WriteLineAsync(JsonSerializer.Serialize(new { id, method = "connection_list", @params = (object?)null }));
            var responseLine = await reader.ReadLineAsync();
            responseLine.Should().NotBeNull();
            using var doc = JsonDocument.Parse(responseLine!);
            return doc.RootElement.GetProperty("id").GetInt32();
        }

        (await RoundTrip(clientA, 1)).Should().Be(1);
        (await RoundTrip(clientB, 2)).Should().Be(2);

    }
}
