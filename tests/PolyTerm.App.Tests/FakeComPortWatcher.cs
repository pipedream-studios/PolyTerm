using PolyTerm.App.Serial;
using PolyTerm.Protocols.Serial;

namespace PolyTerm.App.Tests;

/// <summary>Reports the ports it's given: none, unless a test sets some.</summary>
internal sealed class FakeComPortWatcher : IComPortWatcher
{
    public IReadOnlyList<DetectedComPort> CurrentPorts { get; set; } = [];
    public event EventHandler? PortsChanged;
    public void RaisePortsChanged() => PortsChanged?.Invoke(this, EventArgs.Empty);
}
