using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="SessionTabViewModel.LiveResizeUnsupported"/>, the tab indicator shown when a native-host
/// session's server can't change its resolution live, against a fake <see cref="INativeHostChannel"/>.
/// </summary>
public sealed class SessionTabViewModelResizeTests
{
    private sealed class FakeNativeHostChannel : INativeHostChannel
    {
        public nint Handle => 1;
        public bool? SupportsLiveResize { get; private set; }
        public event EventHandler? HandleChanged { add { } remove { } }
        public event EventHandler? SupportsLiveResizeChanged;

        public ValueTask ResizeAsync(int width, int height, CancellationToken ct = default) => ValueTask.CompletedTask;
        public (byte[] Data, int Width, int Height)? CaptureSnapshot() => null;
        public ValueTask SendPointerAsync(PointerEvent e, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask SendKeyAsync(KeyEvent e, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask SendCtrlAltDeleteAsync(CancellationToken ct = default) => ValueTask.CompletedTask;

        public void SetSupportsLiveResize(bool? value)
        {
            if (SupportsLiveResize == value) return;
            SupportsLiveResize = value;
            SupportsLiveResizeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static async Task PumpDispatcher() =>
        await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { });

    [AvaloniaFact]
    public async Task LiveResizeUnsupported_IsFalse_UntilTheChannelReportsUnsupported()
    {
        var nativeHost = new FakeNativeHostChannel();
        using var tab = new SessionTabViewModel(new FakeSession { NativeHost = nativeHost });

        tab.LiveResizeUnsupported.Should().BeFalse();

        nativeHost.SetSupportsLiveResize(false);
        await PumpDispatcher();

        tab.LiveResizeUnsupported.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task LiveResizeUnsupported_GoesFalseAgain_IfTheChannelLaterReportsSupported()
    {
        var nativeHost = new FakeNativeHostChannel();
        using var tab = new SessionTabViewModel(new FakeSession { NativeHost = nativeHost });
        nativeHost.SetSupportsLiveResize(false);
        await PumpDispatcher();
        tab.LiveResizeUnsupported.Should().BeTrue();

        nativeHost.SetSupportsLiveResize(true);
        await PumpDispatcher();

        tab.LiveResizeUnsupported.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Dispose_UnsubscribesFromSupportsLiveResizeChanged_SoLaterChangesAreIgnored()
    {
        var nativeHost = new FakeNativeHostChannel();
        var tab = new SessionTabViewModel(new FakeSession { NativeHost = nativeHost });
        tab.Dispose();

        nativeHost.SetSupportsLiveResize(false);
        await PumpDispatcher();

        tab.LiveResizeUnsupported.Should().BeFalse();
    }
}
