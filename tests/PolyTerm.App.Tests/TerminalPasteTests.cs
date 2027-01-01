using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Pasting in a terminal, with and without bracketed paste, which lets a program tell it from typing (issues #894 and #913).</summary>
public sealed class TerminalPasteTests
{
    private const string On = "\u001b[?2004h", Off = "\u001b[?2004l";

    private sealed class RecordingChannel : ITerminalChannel
    {
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public StringBuilder Sent { get; } = new();
        public string TerminalType => "xterm-256color";
        public bool PastesTextUnchanged { get; init; }

        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Sent.Append(Encoding.UTF8.GetString(data.Span));
            return ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;

        public void Emit(string text) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes(text));
    }

    /// <summary>What the program is sent when <paramref name="text"/> is pasted after it printed <paramref name="output"/>.</summary>
    private static async Task<string> Paste(string output, string text, bool unchanged = false)
    {
        var channel = new RecordingChannel { PastesTextUnchanged = unchanged };
        var surface = new TerminalSurface { Channel = channel };
        var window = new Window { Width = 800, Height = 600, Content = surface };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            surface.Focus();
            channel.Emit(output);
            await window.Clipboard!.SetTextAsync(text);
            window.KeyPressQwerty(PhysicalKey.V,
                OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control | RawInputModifiers.Shift);
            Dispatcher.UIThread.RunJobs();
            return channel.Sent.ToString();
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("", "one\ttwo – é 🙂\u0003", "one\ttwo – é 🙂\u0003")]
    [InlineData("", "one\ntwo\n", "one\rtwo\r")]
    [InlineData("", "one\r\ntwo\r\n", "one\rtwo\r")]
    [InlineData("", "one\rtwo\r", "one\rtwo\r")]
    [InlineData("", "one\r\n\r\ntwo\n\nthree", "one\r\rtwo\r\rthree")] // Empty lines stay.
    [InlineData(On + Off, "one\r\ntwo\n", "one\rtwo\r")]
    public async Task WithTheModeOff_TextIsSentAsIfTyped_AndEachLineEndingIsOneEnter(string output, string text, string sent) =>
        (await Paste(output, text)).Should().Be(sent);

    /// <summary>A raw TCP connection, where a server may need the line endings as they are.</summary>
    [AvaloniaFact]
    public async Task AChannelThatTakesTextUnchanged_GetsItsLineEndings() =>
        (await Paste("", "one\r\ntwo\n", unchanged: true)).Should().Be("one\r\ntwo\n");

    [AvaloniaTheory]
    [InlineData("one")]
    [InlineData("one\ttwo – é 🙂")]
    public async Task WithTheModeOn_TextIsMarked(string text) =>
        (await Paste(On, text)).Should().Be($"\u001b[200~{text}\u001b[201~");

    [AvaloniaTheory]
    [InlineData("one\ntwo\n")]
    [InlineData("one\r\ntwo\r\n")]
    [InlineData("one\rtwo\r")]
    public async Task WithTheModeOn_EachLineEndingIsOneEnter(string text) =>
        (await Paste(On, text)).Should().Be("\u001b[200~one\rtwo\r\u001b[201~");

    [AvaloniaTheory]
    [InlineData("a\u001b[201~b", "a[201~b")]
    [InlineData("a\u001b[20\u001b[201~1~b", "a[20[201~1~b")] // Taking out the inner marker would make another.
    [InlineData("a\u009b201~b", "a201~b")] // The marker with the one-character form of ESC [.
    [InlineData("a\u0003\u001a\u001cb", "ab")] // Ctrl+C, Ctrl+Z and Ctrl+\ end a paste in bash.
    public async Task NothingInTheText_CanEndThePaste(string text, string sent) =>
        (await Paste(On, text)).Should().Be($"\u001b[200~{sent}\u001b[201~");
}
