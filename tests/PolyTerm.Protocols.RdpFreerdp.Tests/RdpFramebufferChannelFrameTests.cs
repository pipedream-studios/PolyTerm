using System.Runtime.InteropServices;
using AwesomeAssertions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.RdpFreerdp.Tests;

/// <summary>
/// What the channel passes on from the frames the shim hands it (issue #361: xrdp's login and error
/// screens arrive with alpha 0, and showed as nothing). Calls the shim's callback directly, so neither
/// the native library nor a server is needed.
/// </summary>
public sealed class RdpFramebufferChannelFrameTests : IDisposable
{
    private const int Width = 8;
    private const int Height = 6;

    private static readonly byte[] Teal = [0, 156, 181, 255];
    private static readonly byte[] Black = [0, 0, 0, 255];

    private readonly RdpFreerdpFramebufferChannel _channel = new();
    private readonly List<FramebufferRegionUpdatedEventArgs> _updates = [];

    public RdpFramebufferChannelFrameTests() => _channel.RegionUpdated += (_, e) => _updates.Add(e);

    public void Dispose() => _channel.Dispose();

    [Fact]
    public void WhatTheServerDraws_IsPassedOnOpaque_WithItsColoursUnchanged()
    {
        Draw(x: 0, y: 0, width: Width, height: Height);

        Draw(x: 2, y: 1, width: 3, height: 2, alpha: 0);

        var update = _updates[1];
        (update.X, update.Y, update.Width, update.Height).Should().Be((2, 1, 3, 2));
        update.Data.ToArray().Should().Equal(Enumerable.Repeat(Teal, 3 * 2).SelectMany(p => p));
        PixelAt(_channel.CaptureSnapshot()!, Width, 4, 2).Should().Equal(Teal);
    }

    [Fact]
    public void TheFirstUpdate_CoversTheWholeDesktop_BlackWhereNothingIsDrawn()
    {
        Draw(x: 2, y: 1, width: 3, height: 2, alpha: 0);

        var update = _updates.Should().ContainSingle().Subject;
        (update.X, update.Y, update.Width, update.Height).Should().Be((0, 0, Width, Height));
        var frame = update.Data.ToArray();
        for (var y = 0; y < Height; y++)
        for (var x = 0; x < Width; x++)
            PixelAt(frame, Width, x, y).Should().Equal(x is >= 2 and < 5 && y is >= 1 and < 3 ? Teal : Black,
                "that's the pixel at {0},{1}", x, y);
        _channel.CaptureSnapshot().Should().Equal(frame);
    }

    [Fact]
    public void AfterTheDesktopChangesSize_TheNextUpdateCoversAllOfItAgain()
    {
        Draw(x: 0, y: 0, width: Width, height: Height);

        Draw(x: 0, y: 0, width: 1, height: 1, desktopWidth: 4, desktopHeight: 3);

        var update = _updates[1];
        (update.X, update.Y, update.Width, update.Height).Should().Be((0, 0, 4, 3));
        PixelAt(update.Data.ToArray(), 4, 3, 2).Should().Equal(Black);
        (_channel.Width, _channel.Height).Should().Be((4, 3));
    }

    [Fact]
    public async Task ResizeAsync_ReportsNotSent_BecauseRdpDoesNotSupportDynamicResizeYet()
    {
        var result = await _channel.ResizeAsync(1280, 720, TestContext.Current.CancellationToken);

        result.Sent.Should().BeFalse();
        result.Reason.Should().Contain("RDP").And.Contain("resiz");
    }

    /// <summary>
    /// Has the shim report one teal region. As in the shim, the buffer starts at the region and its rows
    /// are the whole desktop's stride apart.
    /// </summary>
    private void Draw(int x, int y, int width, int height, byte alpha = 255,
        int desktopWidth = Width, int desktopHeight = Height)
    {
        var stride = desktopWidth * 4;
        var desktop = new byte[stride * desktopHeight];
        for (var row = y; row < y + height; row++)
        for (var column = x; column < x + width; column++)
            new byte[] { Teal[0], Teal[1], Teal[2], alpha }.CopyTo(desktop, row * stride + column * 4);

        var pinned = GCHandle.Alloc(desktop, GCHandleType.Pinned);
        try
        {
            _channel.OnFramebuffer(0, pinned.AddrOfPinnedObject() + y * stride + x * 4,
                desktopWidth, desktopHeight, x, y, width, height, stride);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static byte[] PixelAt(byte[] frame, int frameWidth, int x, int y) =>
        frame.AsSpan((y * frameWidth + x) * 4, 4).ToArray();
}
