using System.Runtime.InteropServices;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// Covers post-connect RDP disconnects from the server (issue #380): error classification, the channel
/// reporting state=0 after a successful connect, and the session transitioning to Closed or Faulted
/// with the FreeRDP reason. Calls <see cref="RdpFreerdpFramebufferChannel.OnState"/> and
/// <see cref="RdpFreerdpFramebufferChannel.OnFramebuffer"/> directly, so no native shim or server is needed.
/// </summary>
public sealed class RdpDisconnectTests
{
    private const uint LogoffByUser = RdpDisconnectError.LogoffByUser;
    private const uint DisconnectByUser = RdpDisconnectError.RpcInitiatedDisconnectByUser;
    private const uint DisconnectedByOther = 0x00010005;
    private const uint IdleTimeout = 0x00010003;

    private const string LogoffMessage =
        "The disconnection was initiated by the user logging off their session on the server. (0x0001000C)";
    private const string OtherConnectionMessage =
        "Another user connected to the server, forcing the disconnection of the current connection. (0x00010005)";

    [Theory]
    [InlineData(0u)]
    [InlineData(DisconnectByUser)]
    [InlineData(LogoffByUser)]
    public void CleanCodes_AfterDesktopShown_AreClassifiedAsCleanClose(uint errorCode)
    {
        RdpDisconnectError.IsCleanClose(errorCode, hadDesktopFrame: true).Should().BeTrue();
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(DisconnectByUser)]
    [InlineData(LogoffByUser)]
    public void CleanCodes_BeforeAnyDesktopPixel_AreClassifiedAsFault(uint errorCode)
    {
        RdpDisconnectError.IsCleanClose(errorCode, hadDesktopFrame: false).Should().BeFalse();
    }

    [Theory]
    [InlineData(DisconnectedByOther, true)]
    [InlineData(DisconnectedByOther, false)]
    [InlineData(IdleTimeout, true)]
    [InlineData(0x0002000Du, true)]
    public void NonUserDisconnectCodes_AreAlwaysClassifiedAsFault(uint errorCode, bool hadDesktopFrame)
    {
        RdpDisconnectError.IsCleanClose(errorCode, hadDesktopFrame).Should().BeFalse();
    }

    [Fact]
    public void ToException_BeforeDesktopShown_MentionsNoDesktopAndIncludesDetail()
    {
        var ex = RdpDisconnectError.ToException(LogoffMessage, LogoffByUser, hadDesktopFrame: false);

        ex.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .Be($"The server ended the RDP session before showing a desktop: {LogoffMessage}");
    }

    [Fact]
    public void ToException_AfterDesktopShown_IncludesFreeRdpDetail()
    {
        var ex = RdpDisconnectError.ToException(OtherConnectionMessage, DisconnectedByOther, hadDesktopFrame: true);

        ex.Should().BeOfType<InvalidOperationException>().Which.Message.Should()
            .Be($"The RDP session ended unexpectedly: {OtherConnectionMessage}");
    }

    [Fact]
    public void ToException_WithoutMessage_FallsBackToHexCodeOrGenericText()
    {
        RdpDisconnectError.ToException(null, DisconnectedByOther, hadDesktopFrame: true).Message
            .Should().Contain("0x00010005");
        RdpDisconnectError.ToException(null, 0, hadDesktopFrame: false).Message
            .Should().Be("The server ended the RDP session before showing a desktop.");
    }

    [Fact]
    public void Channel_PostConnectStateZero_RaisesDisconnectedOnceWithMessageAndCode()
    {
        using var channel = new RdpFreerdpFramebufferChannel();
        var events = new List<RdpDisconnectedEventArgs>();
        channel.Disconnected += (_, e) => events.Add(e);

        channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
        DrawPixel(channel, r: 10, g: 20, b: 30);
        RaiseStateZero(channel, OtherConnectionMessage, DisconnectedByOther);
        RaiseStateZero(channel, OtherConnectionMessage, DisconnectedByOther);

        var disconnected = events.Should().ContainSingle().Subject;
        disconnected.Message.Should().Be(OtherConnectionMessage);
        disconnected.ErrorCode.Should().Be(DisconnectedByOther);
        disconnected.HadDesktopFrame.Should().BeTrue();
    }

    [Fact]
    public void Channel_AllBlackCanvas_DoesNotCountAsDesktopFrame()
    {
        using var channel = new RdpFreerdpFramebufferChannel();
        RdpDisconnectedEventArgs? disconnected = null;
        channel.Disconnected += (_, e) => disconnected = e;

        channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
        DrawPixel(channel, r: 0, g: 0, b: 0);
        RaiseStateZero(channel, LogoffMessage, LogoffByUser);

        disconnected.Should().NotBeNull();
        disconnected!.HadDesktopFrame.Should().BeFalse("an all-black initial canvas is not a rendered desktop");
    }

    [Fact]
    public void Channel_StateZeroWithoutPriorConnect_DoesNotRaiseDisconnected()
    {
        using var channel = new RdpFreerdpFramebufferChannel();
        var raised = false;
        channel.Disconnected += (_, _) => raised = true;

        RaiseStateZero(channel, LogoffMessage, LogoffByUser);

        raised.Should().BeFalse();
    }

    [Fact]
    public async Task Session_LogoffBeforeAnyDesktopFrame_FaultsAndReportsReasonBeforeStateChange()
    {
        var ct = TestContext.Current.CancellationToken;
        RdpFreerdpFramebufferChannel? capturedChannel = null;
        await using var session = CreateSession((channel, _, _, _, _, _, _, _, _, _, _, _) =>
        {
            capturedChannel = channel;
            channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
            return Task.CompletedTask;
        });

        var order = new List<string>();
        SessionErrorEventArgs? error = null;
        var states = new List<SessionState>();
        session.ErrorOccurred += (_, e) => { error = e; order.Add("error"); };
        session.StateChanged += (_, e) => { states.Add(e.Current); if (e.Current == SessionState.Faulted) order.Add("faulted"); };

        await session.ConnectAsync(ct);
        session.State.Should().Be(SessionState.Connected);

        // Mirrors the xrdp failure in issue #380: an all-black initial canvas, then ERRINFO_LOGOFF_BY_USER.
        DrawPixel(capturedChannel!, r: 0, g: 0, b: 0);
        RaiseStateZero(capturedChannel!, LogoffMessage, LogoffByUser);

        session.State.Should().Be(SessionState.Faulted);
        states.Should().Equal(SessionState.Connecting, SessionState.Connected, SessionState.Faulted);
        error.Should().NotBeNull();
        error!.IsFatal.Should().BeTrue();
        error.Exception.Message.Should().Contain("before showing a desktop").And.Contain("0x0001000C");
        order.Should().Equal("error", "faulted");
    }

    [Theory]
    [InlineData(0u, null)]
    [InlineData(DisconnectByUser, "The disconnection was initiated by an administrative tool on the server running in the user's session. (0x0001000B)")]
    [InlineData(LogoffByUser, LogoffMessage)]
    public async Task Session_UserLogoffAfterDesktopShown_ClosesCleanlyWithoutError(uint errorCode, string? message)
    {
        var ct = TestContext.Current.CancellationToken;
        RdpFreerdpFramebufferChannel? capturedChannel = null;
        await using var session = CreateSession((channel, _, _, _, _, _, _, _, _, _, _, _) =>
        {
            capturedChannel = channel;
            channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
            return Task.CompletedTask;
        });

        var errorRaised = false;
        session.ErrorOccurred += (_, _) => errorRaised = true;

        await session.ConnectAsync(ct);
        DrawPixel(capturedChannel!, r: 24, g: 120, b: 200);
        RaiseStateZero(capturedChannel!, message, errorCode);

        session.State.Should().Be(SessionState.Closed);
        errorRaised.Should().BeFalse();
    }

    [Fact]
    public async Task Session_UnexpectedServerDisconnectAfterDesktopShown_FaultsWithReason()
    {
        var ct = TestContext.Current.CancellationToken;
        RdpFreerdpFramebufferChannel? capturedChannel = null;
        await using var session = CreateSession((channel, _, _, _, _, _, _, _, _, _, _, _) =>
        {
            capturedChannel = channel;
            channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
            return Task.CompletedTask;
        });

        SessionErrorEventArgs? error = null;
        session.ErrorOccurred += (_, e) => error = e;

        await session.ConnectAsync(ct);
        DrawPixel(capturedChannel!, r: 255, g: 255, b: 255);
        RaiseStateZero(capturedChannel!, OtherConnectionMessage, DisconnectedByOther);

        session.State.Should().Be(SessionState.Faulted);
        error.Should().NotBeNull();
        error!.Exception.Message.Should().Contain(OtherConnectionMessage);

        // Calling DisconnectAsync after an async fault must be a no-op and keep Faulted.
        await session.DisconnectAsync(ct);
        session.State.Should().Be(SessionState.Faulted);
    }

    [Fact]
    public async Task Session_ClientInitiatedDisconnect_IgnoresCallbackAndClosesWithoutError()
    {
        var ct = TestContext.Current.CancellationToken;
        RdpFreerdpFramebufferChannel? capturedChannel = null;
        await using var session = CreateSession((channel, _, _, _, _, _, _, _, _, _, _, _) =>
        {
            capturedChannel = channel;
            channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
            return Task.CompletedTask;
        });

        var errorRaised = false;
        session.ErrorOccurred += (_, _) => errorRaised = true;

        await session.ConnectAsync(ct);
        await session.DisconnectAsync(ct);
        RaiseStateZero(capturedChannel!, OtherConnectionMessage, DisconnectedByOther);

        session.State.Should().Be(SessionState.Closed);
        errorRaised.Should().BeFalse();
    }

    [Fact]
    public async Task Session_DisconnectArrivingBeforeConnectReturns_FailsConnectAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var session = CreateSession((channel, _, _, _, _, _, _, _, _, _, _, _) =>
        {
            channel.OnState(0, state: 1, message: 0, errorCode: 0, credentialsMissing: 0);
            RaiseStateZero(channel, LogoffMessage, LogoffByUser);
            return Task.CompletedTask;
        });

        SessionErrorEventArgs? error = null;
        session.ErrorOccurred += (_, e) => error = e;

        var act = () => session.ConnectAsync(ct);
        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("before showing a desktop").And.Contain("0x0001000C");
        session.State.Should().Be(SessionState.Faulted);
        error.Should().NotBeNull();
    }

    private static RdpFreerdpSession CreateSession(RdpFreerdpSession.ConnectChannelAsync connectChannel)
    {
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = new ConnectionProfile { Name = "xrdp-box", ProtocolId = "rdp", Host = "127.0.0.1" },
            HostKeyPolicy = RdpStandInServer.TrustAny,
        };
        return new RdpFreerdpSession(ctx, NullLoggerFactory.Instance, connectChannel);
    }

    private static void RaiseStateZero(RdpFreerdpFramebufferChannel channel, string? message, uint errorCode)
    {
        var ptr = message is not null ? Marshal.StringToCoTaskMemUTF8(message) : 0;
        try
        {
            channel.OnState(0, state: 0, ptr, errorCode, credentialsMissing: 0);
        }
        finally
        {
            if (ptr != 0) Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static void DrawPixel(RdpFreerdpFramebufferChannel channel, byte r, byte g, byte b)
    {
        var pixel = new byte[] { r, g, b, 0 };
        var pinned = GCHandle.Alloc(pixel, GCHandleType.Pinned);
        try
        {
            channel.OnFramebuffer(0, pinned.AddrOfPinnedObject(), 1, 1, 0, 0, 1, 1, 4);
        }
        finally
        {
            pinned.Free();
        }
    }
}
