using System.IO.Pipes;
using System.Text;
using System.Text.Json;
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
/// Covers the framebuffer_* MCP tools' dispatch/capability-checking logic in <see cref="McpBridgeService"/>
/// against a fake <see cref="IFramebufferChannel"/> (a VNC-shaped session) over a real pipe connection —
/// the actual Win32/GDI+ RDP capture and X11-keysym VNC conversions are covered separately
/// (<c>Win32NativeWindowInputTests</c>, <c>VncPixelFormatTests</c>); this checks that
/// <c>McpBridgeService</c> routes framebuffer_screenshot/click/type/key/resize correctly, gates the
/// state-changing ones, and rejects sessions with no graphical-desktop capability at all.
/// </summary>
[Collection("AppSettings")]
public sealed class McpBridgeServiceFramebufferToolsTests
{
    private static (McpBridgeService Service, Mock<ISessionManager> Sessions, string PipeName) MakeService(IApprovalGate gate)
    {
        var pipeName = TestPipe.NewName();
        var sessions = new Mock<ISessionManager>();
        var profiles = new Mock<IProfileStore>();
        profiles.Setup(p => p.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());

        var service = new McpBridgeService(sessions.Object, profiles.Object, gate, NullLogger<McpBridgeService>.Instance, pipeName);
        return (service, sessions, pipeName);
    }

    private static async Task<JsonElement> CallAsync(string pipeName, string method, object @params)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await client.ConnectAsync(cts.Token);

        var noBomUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var reader = new StreamReader(client, noBomUtf8, leaveOpen: true);
        var writer = new StreamWriter(client, noBomUtf8, leaveOpen: true) { AutoFlush = true };

        await writer.WriteLineAsync(JsonSerializer.Serialize(new { id = 1, method, @params }));
        var line = await reader.ReadLineAsync();
        using var doc = JsonDocument.Parse(line!);
        return doc.RootElement.Clone();
    }

    // AvaloniaFact, not Fact: framebuffer_screenshot's PNG encoding runs via
    // Dispatcher.UIThread.InvokeAsync (McpBridgeService.EncodePngBase64Async) — without a headless
    // Avalonia dispatcher pump running (which only [AvaloniaFact] sets up), that call hangs forever
    // waiting for a UI thread that never processes queued work. Confirmed this exact hang for real:
    // this test was originally [Fact] and hung the whole test run indefinitely until diagnosed.
    //
    // Does NOT assert image_base64 is non-empty: confirmed separately
    // (WriteableBitmapHeadlessSaveDiagnosticTests) that Avalonia.Headless's stub renderer produces
    // zero PNG bytes from WriteableBitmap.Save() — a real environment limitation, not a product bug.
    // This test instead verifies everything that IS observable under headless: the call succeeds
    // (doesn't hang, doesn't error), reaches real encoding, and reports the correct dimensions.
    [AvaloniaFact]
    public async Task FramebufferScreenshot_ReturnsImageBase64Key_AndCorrectDimensions_ForASessionWithAFramebuffer()
    {
        var (service, sessions, pipeName) = MakeService(Mock.Of<IApprovalGate>());
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_screenshot", new { session_id = session.SessionId.ToString() });

            root.TryGetProperty("error", out _).Should().BeFalse();
            root.GetProperty("result").TryGetProperty("image_base64", out _).Should().BeTrue();
            root.GetProperty("result").GetProperty("width").GetInt32().Should().Be(2);
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task FramebufferClick_SendsPressThenRelease_AndGoesThroughTheApprovalGate()
    {
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferClick, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_click", new { session_id = session.SessionId.ToString(), x = 5, y = 7, button = "right" });

            root.TryGetProperty("error", out _).Should().BeFalse();
            channel.PointerEvents.Should().HaveCount(2);
            channel.PointerEvents[0].Event.Kind.Should().Be(PointerEventKind.Press);
            channel.PointerEvents[1].Event.Kind.Should().Be(PointerEventKind.Release);
            channel.PointerEvents[0].Event.Button.Should().Be(PointerButton.Right);
            channel.PointerEvents[0].Event.X.Should().Be(5);
            channel.PointerEvents[0].Event.Y.Should().Be(7);
            var approval = root.GetProperty("result").GetProperty("approval");
            approval.GetProperty("policy").GetString().Should().Be("Allow");
            approval.GetProperty("decided_by").GetString().Should().Be("policy");
            gate.Verify(g => g.CheckAsync(McpAction.FramebufferClick, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { await service.DisposeAsync(); }
    }

    public static TheoryData<string, string> Denials => new()
    {
        { "user",     "the user rejected it at the approval prompt" },
        { "deny",     "the MCP approval policy is Deny" },
        { "nowindow", "approval is required but there is no main window to show the prompt in, so it was denied (fail closed)" },
    };

    [Theory]
    [MemberData(nameof(Denials))]
    public async Task FramebufferClick_IsDenied_WhenTheApprovalGateRefuses_AndSaysWhy(string kind, string reason)
    {
        var decision = kind switch
        {
            "user"     => ApprovalDecision.ByUser(false),
            "deny"     => ApprovalDecision.ByPolicy("Deny"),
            _          => ApprovalDecision.NoWindowToPrompt,
        };
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferClick, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decision);
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_click", new { session_id = session.SessionId.ToString(), x = 1, y = 1 });

            root.TryGetProperty("error", out var error).Should().BeTrue();
            error.GetString().Should().Be($"Denied by MCP approval policy for 'vnc-box': {reason}.");
            channel.PointerEvents.Should().BeEmpty("a denied click should never reach the channel");
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task FramebufferType_SendsPressAndReleaseKeyEvents_PerCharacter()
    {
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferType, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_type", new { session_id = session.SessionId.ToString(), text = "hi" });

            root.TryGetProperty("error", out _).Should().BeFalse();
            channel.KeyEvents.Should().HaveCount(4); // press+release for each of 'h' and 'i'
            channel.KeyEvents[0].KeySymbol.Should().Be(((int)'h').ToString(System.Globalization.CultureInfo.InvariantCulture));
            channel.KeyEvents[0].Kind.Should().Be(KeyEventKind.Press);
            channel.KeyEvents[1].Kind.Should().Be(KeyEventKind.Release);
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task FramebufferResize_CallsResizeAsync_GoesThroughTheApprovalGate_AndReportsSent()
    {
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferResize, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_resize", new { session_id = session.SessionId.ToString(), width = 1024, height = 768 });

            root.TryGetProperty("error", out _).Should().BeFalse();
            var result = root.GetProperty("result");
            result.GetProperty("ok").GetBoolean().Should().BeTrue();
            result.GetProperty("sent").GetBoolean().Should().BeTrue();
            result.GetProperty("width").GetInt32().Should().Be(1024);
            result.GetProperty("height").GetInt32().Should().Be(768);
            result.GetProperty("approval").GetProperty("policy").GetString().Should().Be("Allow");
            channel.LastResize.Should().Be((1024, 768));
            gate.Verify(g => g.CheckAsync(McpAction.FramebufferResize, It.IsAny<ConnectionProfile>(), "resize to 1024x768", It.IsAny<CancellationToken>()), Times.Once);
        }
        finally { await service.DisposeAsync(); }
    }

    [Theory]
    [MemberData(nameof(Denials))]
    public async Task FramebufferResize_IsDenied_WhenTheApprovalGateRefuses_AndNeverCallsResizeAsync(string kind, string reason)
    {
        var decision = kind switch
        {
            "user" => ApprovalDecision.ByUser(false),
            "deny" => ApprovalDecision.ByPolicy("Deny"),
            _      => ApprovalDecision.NoWindowToPrompt,
        };
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferResize, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(decision);
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_resize", new { session_id = session.SessionId.ToString(), width = 1024, height = 768 });

            root.TryGetProperty("error", out var error).Should().BeTrue();
            error.GetString().Should().Be($"Denied by MCP approval policy for 'vnc-box': {reason}.");
            channel.LastResize.Should().BeNull("a denied resize must never reach the channel");
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task FramebufferResize_ReturnsError_WhenTheChannelReportsNotSent()
    {
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferResize, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel
        {
            NextResizeResult = FramebufferResizeResult.NotSent("RDP sessions do not support dynamic desktop resizing yet."),
        };
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "rdp-box", ProtocolId = "rdp" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_resize", new { session_id = session.SessionId.ToString(), width = 1024, height = 768 });

            root.TryGetProperty("error", out var error).Should().BeTrue();
            error.GetString().Should().Contain("RDP sessions do not support dynamic desktop resizing");
        }
        finally { await service.DisposeAsync(); }
    }

    [Theory]
    [InlineData(0, 768)]
    [InlineData(1024, 0)]
    [InlineData(-100, 768)]
    public async Task FramebufferResize_ReturnsError_ForNonPositiveDimensions(int width, int height)
    {
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(McpAction.FramebufferResize, It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var (service, sessions, pipeName) = MakeService(gate.Object);
        var channel = new FakeFramebufferChannel();
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "vnc-box", ProtocolId = "vnc" }, Framebuffer = channel };
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_resize", new { session_id = session.SessionId.ToString(), width, height });

            root.TryGetProperty("error", out var error).Should().BeTrue();
            error.GetString().Should().Contain("positive");
            channel.LastResize.Should().BeNull();
        }
        finally { await service.DisposeAsync(); }
    }

    [Fact]
    public async Task FramebufferScreenshot_ReturnsAClearError_ForASessionWithNoGraphicalDesktop()
    {
        var (service, sessions, pipeName) = MakeService(Mock.Of<IApprovalGate>());
        var session = new FakeSession { Profile = new ConnectionProfile { Name = "ssh-box", ProtocolId = "ssh" } }; // no Framebuffer, no NativeHost
        try
        {
            service.Start();
            await Task.Delay(200, TestContext.Current.CancellationToken);
            sessions.Raise(s => s.SessionOpened += null, new SessionEventArgs { Session = session });

            var root = await CallAsync(pipeName, "framebuffer_screenshot", new { session_id = session.SessionId.ToString() });

            root.TryGetProperty("error", out var error).Should().BeTrue();
            error.GetString().Should().Contain("no graphical desktop");
        }
        finally { await service.DisposeAsync(); }
    }
}
