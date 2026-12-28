using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// A terminal whose session has ended stays on show (issue #351) but must not send anything to the channel that is
/// left: typing, paste and resizes go nowhere, while the screen can still be read.
/// </summary>
public sealed class TerminalSurfaceReadOnlyTests
{
    private sealed class RecordingChannel : ITerminalChannel
    {
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public List<string> Sent { get; } = [];
        public int Resizes { get; private set; }
        public string TerminalType => "xterm-256color";

        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Sent.Add(Encoding.UTF8.GetString(data.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default)
        {
            Resizes++;
            return ValueTask.CompletedTask;
        }

        public void Emit(string text) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes(text));
    }

    private static (Window Window, TerminalSurface Surface, RecordingChannel Channel) Show(bool readOnly)
    {
        var channel = new RecordingChannel();
        var surface = new TerminalSurface { Channel = channel, IsReadOnly = readOnly };
        var window = new Window { Width = 800, Height = 600, Content = surface };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        surface.Focus();
        channel.Emit("last words\r\n");
        return (window, surface, channel);
    }

    [AvaloniaFact]
    public void Live_TypingReachesTheChannel()
    {
        var (window, _, channel) = Show(readOnly: false);
        using var _ = Disposable.Create(window.Close);

        window.KeyTextInput("a");
        Dispatcher.UIThread.RunJobs();

        channel.Sent.Should().Equal("a");
    }

    [AvaloniaFact]
    public void OnlyCtrlC_IsAnnounced_ForTheTerminalItWasSentTo()
    {
        var (window, _, channel) = Show(readOnly: false);
        using var _ = Disposable.Create(window.Close);
        var announced = new List<ITerminalChannel>();
        void OnCtrlC(ITerminalChannel c) { if (ReferenceEquals(c, channel)) announced.Add(c); }
        TerminalInput.CtrlCSent += OnCtrlC;
        using var unsubscribe = Disposable.Create(() => TerminalInput.CtrlCSent -= OnCtrlC);

        window.KeyTextInput("c");
        window.KeyPressQwerty(PhysicalKey.D, RawInputModifiers.Control);
        announced.Should().BeEmpty();
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();

        announced.Should().ContainSingle();
        channel.Sent.Should().EndWith("\x03");
    }

    [AvaloniaFact]
    public void ReadOnly_TypingGoesNowhere_AndStaysUnhandled()
    {
        var (window, _, channel) = Show(readOnly: true);
        using var _ = Disposable.Create(window.Close);

        window.KeyTextInput("a");
        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.KeyPressQwerty(PhysicalKey.C, RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();

        channel.Sent.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ReadOnly_ResizeIsNotSentOn()
    {
        var (window, surface, channel) = Show(readOnly: false);
        using var _ = Disposable.Create(window.Close);
        var resizesWhileLive = channel.Resizes;

        surface.IsReadOnly = true;
        window.Width = 640;
        window.Height = 400;
        Dispatcher.UIThread.RunJobs();

        channel.Resizes.Should().Be(resizesWhileLive, "nobody is on the other end to tell");
    }

    private sealed class Disposable(Action dispose) : IDisposable
    {
        public static IDisposable Create(Action dispose) => new Disposable(dispose);
        public void Dispose() => dispose();
    }
}
