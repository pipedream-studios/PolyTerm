using System.Text.Json;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The serial "Flow Control" choice in the connection editor (issue #342).</summary>
public sealed class NewConnectionViewModelSerialTests
{
    private static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) MakeEditor(ConnectionProfile? existing = null)
    {
        var (vm, saved) = ConnectionEditor.Open([ConnectionEditor.Protocol("serial", "Serial")], existing, "serial");
        vm.Name = "console";
        vm.SerialPortName = "COM9";
        return (vm, saved);
    }

    private static ConnectionProfile SerialProfile(string settingsJson) => new()
    {
        Name = "console", ProtocolId = "serial",
        Settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(settingsJson)!,
    };

    [AvaloniaTheory]
    [InlineData("""{"portName":"COM9"}""", "None")]
    [InlineData("""{"portName":"COM9","flowControl":"XOnXOff"}""", "XON/XOFF")]
    [InlineData("""{"portName":"COM9","flowControl":"requesttosend"}""", "RTS/CTS")]
    [InlineData("""{"portName":"COM9","flowControl":"RequestToSendXOnXOff"}""", "RTS/CTS + XON/XOFF")]
    [InlineData("""{"portName":"COM9","flowControl":"sideways"}""", "None")]
    public void OpeningAProfile_SelectsItsFlowControl(string settingsJson, string label)
    {
        var (vm, _) = MakeEditor(SerialProfile(settingsJson));

        vm.SelectedFlowControl.DisplayName.Should().Be(label);
        vm.FlowControlOptions.Should().Contain(vm.SelectedFlowControl);
    }

    [AvaloniaFact]
    public async Task ANewConnection_SavesNoFlowControlByDefault()
    {
        var (vm, saved) = MakeEditor();

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["flowControl"].GetString().Should().Be("None");
    }

    [AvaloniaFact]
    public async Task TheSelectedFlowControl_IsSavedUnderItsHandshakeName()
    {
        var (vm, saved) = MakeEditor();
        vm.SelectedFlowControl = vm.FlowControlOptions.Single(o => o.DisplayName == "RTS/CTS");

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["flowControl"].GetString().Should().Be("RequestToSend");
    }
}
