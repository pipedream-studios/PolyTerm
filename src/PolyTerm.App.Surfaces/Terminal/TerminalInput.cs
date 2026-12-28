using Avalonia.Interactivity;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>A key pressed, or text typed or pasted, in a terminal, which can be sent to others too.</summary>
/// <param name="bytes">What a terminal is sent.</param>
/// <param name="applicationCursorBytes">What one in application cursor key mode, as a full-screen program sets it, is sent instead.</param>
public sealed class TerminalInput(byte[] bytes, byte[]? applicationCursorBytes = null)
{
    /// <summary>Sends it, as the program in that terminal expects it. A failure is left to the session to report.</summary>
    public void SendTo(ITerminalChannel channel)
    {
        var application = TerminalChannelState.Find(channel)?.Emulator.CursorKeyApplicationMode == true;
        _ = SendAsync(channel, application ? applicationCursorBytes ?? bytes : bytes);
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
