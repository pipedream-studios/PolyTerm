using System.Text;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>A connected session with only the channels a test gives it, whose events the test raises.</summary>
internal sealed class FakeSession : IProtocolSession
{
    public Guid SessionId { get; } = Guid.NewGuid();
    public ConnectionProfile Profile { get; init; } = new() { Name = "test", ProtocolId = "ssh" };
    public SessionState State { get; private set; } = SessionState.Connected;
    public bool DisconnectCalled { get; private set; }

    public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
    public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;

    public ITerminalChannel? Terminal { get; set; }
    public IFramebufferChannel? Framebuffer { get; init; }
    public INativeHostChannel? NativeHost { get; init; }
    public IWebChannel? Web { get; init; }
    public IFileTransferChannel? FileTransfer { get; init; }
    public string? FileTransferUnavailableReason { get; init; }
    public ITunnelManager? Tunnels => null;

    public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task DisconnectAsync(CancellationToken ct = default)
    {
        DisconnectCalled = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void ChangeState(SessionState next)
    {
        var previous = State;
        State = next;
        StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previous, Current = next });
    }

    public void RaiseError(Exception ex, bool isFatal = true) =>
        ErrorOccurred?.Invoke(this, new SessionErrorEventArgs { Exception = ex, IsFatal = isFatal });
}

/// <summary>A terminal that keeps what is sent to it, and prints what a test tells it to.</summary>
internal sealed class FakeTerminalChannel : ITerminalChannel
{
    public StringBuilder Got { get; } = new();
    public bool HasSubscribers => OutputReceived is not null;

    public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
    public string TerminalType => "xterm-256color";

    public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        Got.Append(Encoding.UTF8.GetString(data.Span));
        return ValueTask.CompletedTask;
    }

    public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;

    public void Emit(string text) => Emit(Encoding.UTF8.GetBytes(text));
    public void Emit(byte[] data) => OutputReceived?.Invoke(this, data);
}

/// <summary>A 2x2 remote desktop that keeps the input sent to it.</summary>
internal sealed class FakeFramebufferChannel : IFramebufferChannel
{
    private byte[] _snapshot =
    [
        0x10, 0x20, 0x30, 0xFF,  0x11, 0x21, 0x31, 0xFF,
        0x12, 0x22, 0x32, 0xFF,  0x13, 0x23, 0x33, 0xFF,
    ];

    public FramebufferFormat Format => FramebufferFormat.Rgba32;
    public int Width => 2;
    public int Height => 2;
    public bool SharesClipboard => false;

    public List<(PointerEvent Event, DateTime At)> PointerEvents { get; } = [];
    public List<KeyEvent> KeyEvents { get; } = [];
    public int CtrlAltDeleteCallCount { get; private set; }
    public (int Width, int Height)? LastResize { get; private set; }
    public FramebufferResizeResult NextResizeResult { get; set; } = FramebufferResizeResult.RequestSent;

    public event EventHandler<FramebufferRegionUpdatedEventArgs>? RegionUpdated;
    public event EventHandler<ClipboardPayload>? ClipboardReceived { add { } remove { } }

    public ValueTask SendPointerAsync(PointerEvent e, CancellationToken ct = default)
    {
        PointerEvents.Add((e, DateTime.UtcNow));
        return ValueTask.CompletedTask;
    }

    public ValueTask SendKeyAsync(KeyEvent e, CancellationToken ct = default)
    {
        KeyEvents.Add(e);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendCtrlAltDeleteAsync(CancellationToken ct = default)
    {
        CtrlAltDeleteCallCount++;
        return ValueTask.CompletedTask;
    }

    public ValueTask<FramebufferResizeResult> ResizeAsync(int width, int height, CancellationToken ct = default)
    {
        LastResize = (width, height);
        return ValueTask.FromResult(NextResizeResult);
    }

    public ValueTask SendClipboardAsync(ClipboardPayload payload, CancellationToken ct = default) => ValueTask.CompletedTask;

    public byte[]? CaptureSnapshot() => _snapshot;

    /// <summary>Fills the whole frame with <paramref name="fill"/> and announces it, as a server's update would.</summary>
    public void ChangeFrame(byte fill)
    {
        _snapshot = Enumerable.Repeat(fill, 16).ToArray();
        RegionUpdated?.Invoke(this, new FramebufferRegionUpdatedEventArgs { X = 0, Y = 0, Width = Width, Height = Height, Data = _snapshot });
    }
}
