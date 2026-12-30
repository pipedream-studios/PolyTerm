using PolyTerm.Engine;
using PolyTerm.Terminal;

namespace PolyTerm.App.Surfaces.Terminal;

/// <summary>
/// Follows what the program in a terminal says it is doing (OSC 7501, issue #863), whether or not a
/// <see cref="TerminalSurface"/> shows it. Making one starts the channel's emulator, so a tab opened in the
/// background also answers the program's queries.
///
/// A program that crashed can't say that it has stopped. Where the channel can tell that the shell has the terminal
/// back (a local shell on macOS and Linux), its status is cleared then (issue #871). A result stays.
/// </summary>
public sealed class TerminalStatus : IDisposable
{
    private readonly ITerminalChannel _channel;
    private readonly TerminalChannelState _state;
    private readonly Action<ProgramStatus> _changed;
    private readonly TimeSpan _checkEvery;

    // All under the state's lock.
    private readonly Timer _check;
    private bool _checking;
    private bool _programSeen;
    private bool _disposed;

    /// <param name="changed">Called with each new status, on any thread, and once now if there is one already.</param>
    /// <param name="checkEvery">How often to check whether the program has gone; for tests.</param>
    public TerminalStatus(ITerminalChannel channel, Action<ProgramStatus> changed, TimeSpan? checkEvery = null)
    {
        _channel = channel;
        _changed = changed;
        _checkEvery = checkEvery ?? TimeSpan.FromSeconds(1);
        _check = new Timer(_ => Check());
        _state = TerminalChannelState.For(channel, 80, 24); // resized once it is shown
        lock (_state.Lock)
        {
            _state.StatusChanged += OnChanged;
            if (_state.Emulator.Status is { State: not ProgramState.None } now) OnChanged(now);
        }
    }

    /// <summary>Forgets the status, also a result.</summary>
    public void Clear() { lock (_state.Lock) _state.Emulator.ClearStatus(); }

    public void Dispose()
    {
        lock (_state.Lock)
        {
            _disposed = true;
            _state.StatusChanged -= OnChanged;
            _check.Dispose();
        }
    }

    private void OnChanged(ProgramStatus status)
    {
        _changed(status);
        if (status.State is ProgramState.None or ProgramState.Done or ProgramState.Error)
        {
            if (_checking) _check.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _checking = _programSeen = false;
            return;
        }
        // Only a program that was seen can go: the shell itself may also report, at its prompt.
        if (!_programSeen) _programSeen = _channel.ShellInFront == false;
        if (_checking || _channel.ShellInFront is null) return;
        _checking = true;
        _check.Change(_checkEvery, _checkEvery);
    }

    private void Check()
    {
        lock (_state.Lock)
        {
            if (_disposed || !_checking) return;
            var shellInFront = _channel.ShellInFront;
            if (shellInFront == false) _programSeen = true;
            else if (shellInFront == true && _programSeen) _state.Emulator.ProgramEnded();
        }
    }
}
