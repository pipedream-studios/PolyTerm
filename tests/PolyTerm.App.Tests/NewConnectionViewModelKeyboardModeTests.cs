using System.Text.Json;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The RDP "Keyboard Mode" option (issue #402): Unicode by default, with only "scancode" saved. And the "Keyboard Layout" option that goes with Scancode (issue #447).</summary>
public sealed class NewConnectionViewModelKeyboardModeTests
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
        vm.Name = "linux";
        vm.Host = "linux.example.com";
        return (vm, () => saved);
    }

    private static ConnectionProfile Profile(string protocolId, string settingsJson) => new()
    {
        Name = "host", Host = "host.example.com", ProtocolId = protocolId,
        Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!,
    };

    [AvaloniaFact]
    public async Task ANewRdpConnection_DefaultsToUnicode_AndSavesNothingExtra()
    {
        var (vm, saved) = MakeEditor(initialProtocolId: "rdp");

        vm.SelectedKeyboardMode.Value.Should().Be("unicode");
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("keyboardMode");
    }

    [AvaloniaFact]
    public void AConnectionSavedBeforeTheOption_DefaultsToUnicode()
    {
        var (vm, _) = MakeEditor(Profile("rdp", """{ "username": "user" }"""));

        vm.SelectedKeyboardMode.Value.Should().Be("unicode");
    }

    [AvaloniaFact]
    public void AnUnrecognizedSavedValue_FallsBackToUnicode()
    {
        var (vm, _) = MakeEditor(Profile("rdp", """{ "keyboardMode": "other" }"""));

        vm.SelectedKeyboardMode.Value.Should().Be("unicode");
    }

    [AvaloniaFact]
    public async Task SelectingScancode_IsSaved_AndStillSelectedWhenReopened()
    {
        var (vm, saved) = MakeEditor(initialProtocolId: "rdp");
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "scancode");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["keyboardMode"].GetString().Should().Be("scancode");
        var (reopened, _) = MakeEditor(saved());
        reopened.SelectedKeyboardMode.Value.Should().Be("scancode");
    }

    [AvaloniaFact]
    public async Task SwitchingBackToUnicode_RemovesTheSavedValue()
    {
        var (vm, saved) = MakeEditor(Profile("rdp", """{ "keyboardMode": "scancode" }"""));
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "unicode");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("keyboardMode");
    }

    [AvaloniaTheory]
    [InlineData("vnc")]
    [InlineData("ssh")]
    public async Task NonRdpConnections_DoNotSaveKeyboardMode(string protocolId)
    {
        var (vm, saved) = MakeEditor(initialProtocolId: protocolId);
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "scancode");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("keyboardMode");
    }

    [AvaloniaFact]
    public async Task ScancodeWithNoLayoutChosen_SavesNoLayout()
    {
        var (vm, saved) = MakeEditor(initialProtocolId: "rdp");
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "scancode");

        vm.SelectedKeyboardLayout.Value.Should().BeEmpty();
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("keyboardLayout");
    }

    [AvaloniaFact]
    public async Task AChosenLayout_IsSaved_AndStillSelectedWhenReopened()
    {
        var (vm, saved) = MakeEditor(initialProtocolId: "rdp");
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "scancode");
        vm.SelectedKeyboardLayout = vm.KeyboardLayoutOptions.Single(o => o.DisplayName == "Swiss German");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["keyboardLayout"].GetString().Should().Be("0x0807");
        var (reopened, _) = MakeEditor(saved());
        reopened.SelectedKeyboardLayout.DisplayName.Should().Be("Swiss German");
    }

    [AvaloniaFact]
    public async Task SwitchingBackToUnicode_RemovesTheSavedLayout()
    {
        var (vm, saved) = MakeEditor(Profile("rdp", """{ "keyboardMode": "scancode", "keyboardLayout": "0x0807" }"""));
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "unicode");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("keyboardLayout");
    }

    [AvaloniaFact]
    public void TheLayoutChoice_ShowsOnlyForScancode()
    {
        var (vm, _) = MakeEditor(initialProtocolId: "rdp");
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        vm.IsScancodeSelected.Should().BeFalse();
        vm.SelectedKeyboardMode = vm.KeyboardModeOptions.Single(o => o.Value == "scancode");

        vm.IsScancodeSelected.Should().BeTrue();
        changed.Should().Contain(nameof(vm.IsScancodeSelected));
    }

    [AvaloniaFact]
    public void TheLayoutChoices_AreDistinct()
    {
        var (vm, _) = MakeEditor(initialProtocolId: "rdp");

        vm.KeyboardLayoutOptions.Select(o => o.Value).Should().OnlyHaveUniqueItems();
        vm.KeyboardLayoutOptions.Select(o => o.DisplayName).Should().OnlyHaveUniqueItems();
    }
}
