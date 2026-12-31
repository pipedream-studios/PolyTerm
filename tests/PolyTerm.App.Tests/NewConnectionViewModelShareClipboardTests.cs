using System.Text.Json;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The RDP/VNC "Share clipboard" option (issues #390, #393): on by default, with only "off" saved.</summary>
public sealed class NewConnectionViewModelShareClipboardTests
{
    private static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) MakeEditor(
        ConnectionProfile? existing = null,
        string initialProtocolId = "rdp")
    {
        var (vm, saved) = ConnectionEditor.Open(ConnectionEditor.RdpVncAndSsh, existing, initialProtocolId);
        vm.Name = "win";
        vm.Host = "win.example.com";
        return (vm, saved);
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
