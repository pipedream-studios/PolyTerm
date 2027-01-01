using System.IO.Pipes;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the <c>attach_framebuffer_read</c>/<c>attach_framebuffer_send_pointer</c>/
/// <c>attach_framebuffer_send_key</c>/<c>attach_framebuffer_resize</c> pipe methods, and
/// <c>attach_start</c>/<c>attach_stop</c>'s capability-branching for framebuffer sessions, added for
/// issue #115 (Phase 3 of the daemon-mode/reattach line of work — server-side plumbing only, no CLI UX
/// this pass). Talks to a real <see cref="McpBridgeService"/> over a real named pipe, same discipline as
/// <see cref="McpBridgeServiceAttachTests"/> (the terminal-side equivalent) and
/// <see cref="McpBridgeServiceFramebufferToolsTests"/> (the existing gated-tools equivalent).
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceFramebufferAttachTests
{
    private sealed record Harness(McpBridgeService Service, FakeSession Session, FakeFramebufferChannel Channel, PipeCaller Call);

    private static async Task<(Harness Harness, IAsyncDisposable Cleanup)> StartAsync(IApprovalGate gate, string protocolId, CancellationToken ct)
    {
        var pipeName = TestPipe.NewName();
        var sessions = new Mock<ISessionManager>();
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());

        var service = new McpBridgeService(sessions.Object, profiles.Object, gate, NullLogger<McpBridgeService>.Instance, pipeName);
        service.Start();
        await Task.Delay(200, ct).ConfigureAwait(false);

        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "attach-fb-test", ProtocolId = protocolId }, Framebuffer = channel };
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session });

        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await pipe.ConnectAsync(connectCts.Token).ConfigureAwait(false);

        var caller = new PipeCaller(pipe);
        return (new Harness(service, session, channel, caller), new CombinedDisposable(pipe, service));
    }

    private static Task<(Harness Harness, IAsyncDisposable Cleanup)> StartAsync(CancellationToken ct) =>
        StartAsync(Mock.Of<IApprovalGate>(), "vnc", ct);

    [AvaloniaFact]
    public async Task AttachStart_OnAFramebufferSession_ReturnsKindFramebuffer_AndAnInitialFrame()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(ct);
        await using var __ = cleanup;

        var result = await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);

        result.GetProperty("kind").GetString().Should().Be("framebuffer");
        result.TryGetProperty("image_base64", out _).Should().BeTrue();
        result.GetProperty("width").GetInt32().Should().Be(2);
        result.GetProperty("height").GetInt32().Should().Be(2);
    }

    [AvaloniaFact]
    public async Task AttachFramebufferRead_ReturnsChangedFalse_WhenNothingChangedSinceLastVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(ct);
        await using var __ = cleanup;

        var started = await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        var version = started.GetProperty("version").GetInt64();

        var polled = await h.Call.CallAsync("attach_framebuffer_read", new { session_id = h.Session.SessionId.ToString(), since_version = version }, ct);

        polled.GetProperty("changed").GetBoolean().Should().BeFalse();
        polled.TryGetProperty("image_base64", out _).Should().BeFalse("no encode should happen at all when nothing changed");
    }

    [AvaloniaFact]
    public async Task AttachFramebufferRead_ReturnsANewFrame_AfterRegionUpdatedFires()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(ct);
        await using var __ = cleanup;

        var started = await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        var version = started.GetProperty("version").GetInt64();

        h.Channel.ChangeFrame(0xAA);

        var polled = await h.Call.CallAsync("attach_framebuffer_read", new { session_id = h.Session.SessionId.ToString(), since_version = version }, ct);

        polled.TryGetProperty("image_base64", out _).Should().BeTrue();
        polled.GetProperty("version").GetInt64().Should().BeGreaterThan(version);
    }

    [AvaloniaFact]
    public async Task AttachFramebufferSendPointer_ReachesTheFakeChannel_AsOneEventNotAPressReleasePair()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(Mock.Of<IApprovalGate>(MockBehavior.Strict), "vnc", ct);
        await using var __ = cleanup;

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        await h.Call.CallAsync("attach_framebuffer_send_pointer", new { session_id = h.Session.SessionId.ToString(), x = 5, y = 7, button = "right", kind = "press" }, ct);

        h.Channel.PointerEvents.Should().ContainSingle("attach input sends one raw event per call, unlike the gated framebuffer_click's implicit press+release pair");
        h.Channel.PointerEvents[0].Event.Kind.Should().Be(PointerEventKind.Press);
        h.Channel.PointerEvents[0].Event.Button.Should().Be(PointerButton.Right);
    }

    [AvaloniaFact]
    public async Task AttachFramebufferSendKey_ReachesTheFakeChannel_UngatedAndAsASingleEvent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(Mock.Of<IApprovalGate>(MockBehavior.Strict), "vnc", ct);
        await using var __ = cleanup;

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        await h.Call.CallAsync("attach_framebuffer_send_key", new { session_id = h.Session.SessionId.ToString(), keysym = "65", kind = "press" }, ct);

        h.Channel.KeyEvents.Should().ContainSingle();
        h.Channel.KeyEvents[0].Kind.Should().Be(KeyEventKind.Press);
        h.Channel.KeyEvents[0].KeySymbol.Should().Be("65");
    }

    [AvaloniaFact]
    public async Task AttachFramebufferResize_ReachesTheFakeChannel_Ungated()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(Mock.Of<IApprovalGate>(MockBehavior.Strict), "vnc", ct);
        await using var __ = cleanup;

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        var result = await h.Call.CallAsync("attach_framebuffer_resize", new { session_id = h.Session.SessionId.ToString(), width = 1024, height = 768 }, ct);

        result.GetProperty("sent").GetBoolean().Should().BeTrue();
        h.Channel.LastResize.Should().Be((1024, 768));
    }

    [AvaloniaFact]
    public async Task AttachFramebufferResize_FailsClearly_WhenTheChannelReportsNotSent()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(Mock.Of<IApprovalGate>(MockBehavior.Strict), "rdp", ct);
        await using var __ = cleanup;
        h.Channel.NextResizeResult = FramebufferResizeResult.NotSent("RDP sessions do not support dynamic desktop resizing yet.");

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        var act = () => h.Call.CallAsync("attach_framebuffer_resize", new { session_id = h.Session.SessionId.ToString(), width = 1024, height = 768 }, ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*RDP sessions do not support dynamic desktop resizing*");
    }

    [AvaloniaFact]
    public async Task AttachStart_OnAFramebufferSession_Twice_ThrowsAlreadyAttached()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(ct);
        await using var __ = cleanup;

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);

        var act = () => h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already attached*");
    }

    [AvaloniaFact]
    public async Task AttachStop_OnAFramebufferSession_ReleasesTheLock_SoASecondAttachStartSucceeds()
    {
        var ct = TestContext.Current.CancellationToken;
        var (h, cleanup) = await StartAsync(ct);
        await using var __ = cleanup;

        await h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);
        await h.Call.CallAsync("attach_stop", new { session_id = h.Session.SessionId.ToString() }, ct);

        var act = () => h.Call.CallAsync("attach_start", new { session_id = h.Session.SessionId.ToString() }, ct);

        await act.Should().NotThrowAsync();
    }

    [AvaloniaFact]
    public async Task AttachStart_OnASessionWithNeitherTerminalNorFramebuffer_ThrowsAndDoesNotBlockAFutureAttach()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipeName = TestPipe.NewName();
        var sessions = new Mock<ISessionManager>();
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());

        await using var service = new McpBridgeService(sessions.Object, profiles.Object, Mock.Of<IApprovalGate>(), NullLogger<McpBridgeService>.Instance, pipeName);
        service.Start();
        await Task.Delay(200, ct);

        var session = new FakeSession { Profile = new ConnectionProfile { Name = "web-only", ProtocolId = "http" } }; // no Terminal, no Framebuffer, no NativeHost
        sessions.Raise(s => s.SessionOpened += null, sessions.Object, new SessionEventArgs { Session = session });

        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using (var connectCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await pipe.ConnectAsync(connectCts.Token);
        using var caller = new PipeCaller(pipe);

        var firstAttempt = () => caller.CallAsync("attach_start", new { session_id = session.SessionId.ToString() }, ct);
        await firstAttempt.Should().ThrowAsync<InvalidOperationException>().WithMessage("*neither a terminal nor a graphical desktop*");

        // The session genuinely has no attachable capability, so a second attempt should fail the same
        // way both times - the regression this guards against is it instead failing with "already
        // attached", which would mean the first failed attempt never rolled back its exclusivity claim.
        var secondAttempt = () => caller.CallAsync("attach_start", new { session_id = session.SessionId.ToString() }, ct);
        await secondAttempt.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*neither a terminal nor a graphical desktop*", "a rolled-back claim should fail the same way again, not with 'already attached'");
    }
}
