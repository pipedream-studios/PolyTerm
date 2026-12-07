using System.Text.Json;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The RDP/VNC "Share clipboard" option (issues #390, #393): on by default, with only "off" saved.</summary>
public sealed class NewConnectionViewModelShareClipboardTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) MakeEditor(
        ConnectionProfile? existing = null,
        string initialProtocolId = "rdp")
    {
        ConnectionProfile? saved = null;
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Callback<ConnectionProfile, CancellationToken>((p, _) => saved = p)
            .Returns<ConnectionProfile, CancellationToken>((p, _) => Task.FromResult(p));

        string? reason = null;
        var rdp = new Mock<IProtocolDescriptor>();
        rdp.Setup(d => d.Id).Returns("rdp");
        rdp.Setup(d => d.DisplayName).Returns("RDP");
        rdp.Setup(d => d.DefaultPort).Returns(3389);
        rdp.Setup(d => d.IsAvailable(out reason)).Returns(true);
        var vnc = new Mock<IProtocolDescriptor>();
        vnc.Setup(d => d.Id).Returns("vnc");
        vnc.Setup(d => d.DisplayName).Returns("VNC");
        vnc.Setup(d => d.DefaultPort).Returns(5900);
        vnc.Setup(d => d.IsAvailable(out reason)).Returns(true);
        var ssh = new Mock<IProtocolDescriptor>();
        ssh.Setup(d => d.Id).Returns("ssh");
        ssh.Setup(d => d.DisplayName).Returns("SSH");
        ssh.Setup(d => d.DefaultPort).Returns(22);
        ssh.Setup(d => d.IsAvailable(out reason)).Returns(true);
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns([rdp.Object, vnc.Object, ssh.Object]);
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var tree = new ConnectionTreeViewModel(store.Object, new Mock<ISessionManager>().Object, registry.Object, new FakeComPortWatcher());
        var vm = new NewConnectionViewModel(store.Object, tree, registry.Object, existing,
            initialProtocolId: initialProtocolId, credentialProviders: []);
        vm.Name = "win";
        vm.Host = "win.example.com";
        return (vm, () => saved);
    }

    /// <summary>An existing profile whose settings are the given JSON object, as stored on disk.</summary>
    private static ConnectionProfile Profile(string protocolId, string settingsJson) => new()
    {
        Name = "host", Host = "host.example.com", ProtocolId = protocolId,
        Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!,
    };

    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    public async Task ANewConnection_SharesTheClipboard_AndSavesNothingExtra(string protocolId)
    {
        var (vm, saved) = MakeEditor(initialProtocolId: protocolId);

        vm.SupportsShareClipboard.Should().BeTrue();
        vm.ShareClipboard.Should().BeTrue();
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("shareClipboard");
    }

    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    public void AConnectionSavedBeforeTheOption_SharesTheClipboard(string protocolId)
    {
        var (vm, _) = MakeEditor(Profile(protocolId, """{ "username": "rob" }"""));

        vm.ShareClipboard.Should().BeTrue();
    }

    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    public async Task TurningItOff_IsSaved_AndStillOffWhenReopened(string protocolId)
    {
        var (vm, saved) = MakeEditor(initialProtocolId: protocolId);
        vm.ShareClipboard = false;

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["shareClipboard"].ValueKind.Should().Be(JsonValueKind.False);
        var (reopened, _) = MakeEditor(saved());
        reopened.ShareClipboard.Should().BeFalse();
    }

    [AvaloniaTheory]
    [InlineData("rdp")]
    [InlineData("vnc")]
    public async Task TurningItBackOn_RemovesTheSavedValue(string protocolId)
    {
        var (vm, saved) = MakeEditor(Profile(protocolId, """{ "shareClipboard": false }"""));
        vm.ShareClipboard = true;

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("shareClipboard");
    }

    [AvaloniaFact]
    public async Task ItIsOnlySavedForProtocolsThatSupportIt()
    {
        var (vm, saved) = MakeEditor();
        vm.ShareClipboard = false;
        vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == "ssh");

        vm.SupportsShareClipboard.Should().BeFalse();
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("shareClipboard");
    }
}
