using Moq;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>Opens the connection editor's view model over a store that keeps what it saves.</summary>
internal static class ConnectionEditor
{
    public static IReadOnlyList<IProtocolDescriptor> RdpVncAndSsh =>
        [Protocol("rdp", "RDP", 3389), Protocol("vnc", "VNC", 5900), Protocol("ssh", "SSH", 22)];

    /// <summary>
    /// An editor offering <paramref name="protocols"/>, and what it last saved. It's for a new connection if
    /// <paramref name="existing"/> is null.
    /// </summary>
    public static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) Open(
        IReadOnlyList<IProtocolDescriptor> protocols, ConnectionProfile? existing = null, string? initialProtocolId = null)
    {
        ConnectionProfile? saved = null;
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns(protocols);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, new Mock<ISessionManager>().Object, registry.Object, new FakeComPortWatcher());
        var vm = new NewConnectionViewModel(store.Object, tree, registry.Object, existing,
            initialProtocolId: initialProtocolId, credentialProviders: []);
        return (vm, () => saved);
    }

    /// <summary>A protocol that is available on this computer.</summary>
    public static IProtocolDescriptor Protocol(string id, string name, int port = 0)
    {
        string? reason = null;
        var descriptor = new Mock<IProtocolDescriptor>();
        descriptor.Setup(d => d.Id).Returns(id);
        descriptor.Setup(d => d.DisplayName).Returns(name);
        descriptor.Setup(d => d.DefaultPort).Returns(port);
        descriptor.Setup(d => d.IsAvailable(out reason)).Returns(true);
        return descriptor.Object;
    }
}
