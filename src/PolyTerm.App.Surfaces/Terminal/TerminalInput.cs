using System.Text;
using Avalonia.Interactivity;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>A key pressed, or text typed or pasted, in a terminal, which can be sent to others too.</summary>
/// <param name="bytes">What a terminal is sent.</param>
/// <param name="applicationCursorBytes">What one in application cursor key mode, as a full-screen program sets it, is sent instead.</param>
public sealed class TerminalInput(byte[] bytes, byte[]? applicationCursorBytes = null)
{
    private const byte CtrlC = 0x03;

    // What a terminal in bracketed paste mode is sent instead.
    private byte[]? _bracketedBytes;

    // What a channel that takes pasted text as it is gets instead.
    private byte[]? _unchangedBytes;

    /// <summary>Text pasted: marked as such for a program that asked for that, and otherwise sent as if typed.</summary>
    public static TerminalInput Pasted(string text) =>
        new(Encoding.UTF8.GetBytes(WithEnters(text)))
        {
            _bracketedBytes = Encoding.UTF8.GetBytes($"\u001b[200~{Cleaned(text)}\u001b[201~"),
            _unchangedBytes = Encoding.UTF8.GetBytes(text),
        };

    /// <summary>The text with each line ending as one Enter, as programs take <c>\r\n</c> as two (issue #913).</summary>
    public static string WithEnters(string text) => text.Replace("\r\n", "\r").Replace('\n', '\r');

    // Nothing in the text may end the paste early, or the shell would run the rest. The end marker does, and in bash so
    // do Ctrl+C, Ctrl+Z and Ctrl+\, so control characters are left out.
    private static string Cleaned(string text) =>
        string.Concat(WithEnters(text).Where(c => c is '\r' or '\t' || !char.IsControl(c)));

    /// <summary>
    /// Raised when Ctrl+C was sent to a terminal from the window. The MCP bridge can't see what a person types, and
    /// needs to know when they stopped the command it's waiting for (issue #825).
    /// </summary>
    public static event Action<ITerminalChannel>? CtrlCSent;

    /// <summary>For whoever sends input from the window some other way than <see cref="SendTo"/>.</summary>
    public static void NoteSent(ITerminalChannel channel, ReadOnlySpan<byte> data)
    {
        if (data.Contains(CtrlC)) CtrlCSent?.Invoke(channel);
    }

    /// <summary>Sends it, as the program in that terminal expects it. A failure is left to the session to report.</summary>
    public void SendTo(ITerminalChannel channel)
    {
        var emulator = TerminalChannelState.Find(channel)?.Emulator;
        var data = (emulator?.BracketedPasteMode == true ? _bracketedBytes : null)
            ?? (emulator?.CursorKeyApplicationMode == true ? applicationCursorBytes : null)
            ?? (channel.PastesTextUnchanged ? _unchangedBytes : null)
            ?? bytes;
        _ = SendAsync(channel, data);
        NoteSent(channel, data);
    }

    // Async, so that a channel that throws at once doesn't stop the input reaching the next one.
    private static async Task SendAsync(ITerminalChannel channel, byte[] data) =>
        await channel.SendInputAsync(data).ConfigureAwait(false);
}

/// <summary>For <see cref="TerminalSurface.TypedEvent"/>.</summary>
public sealed class TerminalTypedEventArgs(TerminalInput input) : RoutedEventArgs(TerminalSurface.TypedEvent)
{
    public TerminalInput Input { get; } = input;
}
