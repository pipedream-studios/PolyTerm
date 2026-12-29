using Avalonia.Interactivity;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>A key pressed, or text typed or pasted, in a terminal, which can be sent to others too.</summary>
/// <param name="bytes">What a terminal is sent.</param>
/// <param name="applicationCursorBytes">What one in application cursor key mode, as a full-screen program sets it, is sent instead.</param>
public sealed class TerminalInput(byte[] bytes, byte[]? applicationCursorBytes = null)
{
    private const byte CtrlC = 0x03;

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
        var application = TerminalChannelState.Find(channel)?.Emulator.CursorKeyApplicationMode == true;
        _ = SendAsync(channel, application ? applicationCursorBytes ?? bytes : bytes);
        NoteSent(channel, bytes);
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
