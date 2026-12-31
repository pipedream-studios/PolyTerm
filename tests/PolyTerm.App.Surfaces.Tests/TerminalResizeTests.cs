using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using PolyTerm.Terminal;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>What is selected, and what is in view, stay on the same text when the terminal changes width (issue #882).</summary>
public sealed class TerminalResizeTests
{
    private sealed class FakeChannel : ITerminalChannel
    {
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void Output(string text) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes(text));
    }

    private static string Flat(string text) => string.Concat(text.Where(c => c is not ('\r' or '\n')));

    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(4)]
    public void TheSelection_AndTheScrolledBackView_KeepTheirText(int wheelTurns)
    {
        var channel = new FakeChannel();
        var surface = new TerminalSurface { Channel = channel };
        var window = new Window { Width = 800, Height = 400, Content = surface };
        window.Show();
        try
        {
            // Every line is different, and longer than the window is later on.
            for (var i = 0; i < 100; i++)
                channel.Output($"\r\n{i:000} " + string.Concat(Enumerable.Range(0, 12).Select(n => $"{i:000}{(char)('a' + n)}")));
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick(); // clicks land only on what has been drawn
            for (var i = 0; i < wheelTurns; i++) window.MouseWheel(new Point(100, 100), new Vector(0, 1));

            window.MouseDown(new Point(60, 100), MouseButton.Left);
            window.MouseMove(new Point(200, 140), RawInputModifiers.LeftMouseButton);
            window.MouseUp(new Point(200, 140), MouseButton.Left);
            var selected = surface.GetSelectedText();
            selected.Should().Contain("\n");

            foreach (var width in new[] { 300, 155, 500, 800 })
            {
                window.Width = width;
                Dispatcher.UIThread.RunJobs();
                TerminalChannelState.Find(channel)!.Emulator.Cols.Should().BeInRange(1, width / 5);
                Flat(surface.GetSelectedText()).Should().Be(Flat(selected));
            }
            surface.GetSelectedText().Should().Be(selected);
        }
        finally
        {
            window.Close();
        }
    }
}
