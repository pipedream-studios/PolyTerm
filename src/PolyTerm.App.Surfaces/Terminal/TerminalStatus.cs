using PolyTerm.Engine;
using PolyTerm.Terminal;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>
/// Follows what the program in a terminal says it is doing (OSC 7501, issue #863), whether or not a
/// <see cref="TerminalSurface"/> shows it. Making one starts the channel's emulator, so a tab opened in the
/// background also answers the program's queries.
/// </summary>
public sealed class TerminalStatus : IDisposable
{
    private readonly TerminalChannelState _state;
    private readonly Action<ProgramStatus> _changed;

    /// <param name="changed">Called with each new status, on any thread, and once now if there is one already.</param>
    public TerminalStatus(ITerminalChannel channel, Action<ProgramStatus> changed)
    {
        _changed = changed;
        _state = TerminalChannelState.For(channel, 80, 24); // resized once it is shown
        lock (_state.Lock)
        {
            _state.StatusChanged += changed;
            if (_state.Emulator.Status is { State: not ProgramState.None } now) changed(now);
        }
    }

    public void Dispose() => _state.StatusChanged -= _changed;
}
