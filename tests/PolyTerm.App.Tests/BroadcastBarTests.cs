using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the broadcast bar (issue #353): Enter and Send both send the box's text with a trailing Enter so
/// every session runs it, then clear the box.
/// </summary>
public sealed class BroadcastBarTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>A view model with broadcast armed, recording every payload that reaches the session manager.</summary>
    private static (MainViewModel Vm, List<string> Sent, Mock<ISessionManager> Sessions) MakeViewModel()
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var sent = new List<string>();
        var sessions = new Mock<ISessionManager>();
        sessions.Setup(s => s.BroadcastInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback((ReadOnlyMemory<byte> data, IEnumerable<Guid> _, CancellationToken _) => sent.Add(Encoding.UTF8.GetString(data.Span)))
            .Returns(Task.CompletedTask);
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);
        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        sessions.Setup(s => s.AcceptsBroadcast(It.IsAny<Guid>())).Returns(true);
        var vm = new MainViewModel(sessions.Object, tree);
        vm.Groups.Add(ActionTestHost.MakeTab()); // Somewhere to send to: with no session, the bar sends nothing.
        vm.BroadcastEnabled = true;
        return (vm, sent, sessions);
    }

    private static (Window Window, BroadcastBar Bar, TextBox Input) ShowBar(MainViewModel vm)
    {
        var bar = new BroadcastBar { DataContext = vm };
        var window = new Window { Width = 900, Height = 100, Content = bar };
        window.Show();
        window.UpdateLayout();
        var input = bar.FindControl<TextBox>("BroadcastInput")!;
        input.Focus();
        return (window, bar, input);
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.NumPadEnter)]
    public void EnterInTheBox_SendsTheCommandWithEnter_AndClearsTheBox(PhysicalKey key)
    {
        var (vm, sent, _) = MakeViewModel();
        var (window, _, input) = ShowBar(vm);
        window.KeyTextInput("uptime");

        Press(window, key);

        sent.Should().Equal("uptime\r");
        input.Text.Should().BeEmpty();
        input.IsFocused.Should().BeTrue();

        window.Close();
    }

    [AvaloniaFact]
    public void SendButton_SendsTheCommandWithEnter_ClearsTheBox_AndReturnsFocusToIt()
    {
        var (vm, sent, _) = MakeViewModel();
        var (window, bar, input) = ShowBar(vm);
        window.KeyTextInput("uptime");
        bar.FindControl<Button>("SendButton")!.Focus();

        // A real key press on the focused button, so both its Command and its Click handler run.
        Press(window, PhysicalKey.Enter);

        sent.Should().Equal("uptime\r");
        input.Text.Should().BeEmpty();
        input.IsFocused.Should().BeTrue();

        window.Close();
    }

    [AvaloniaFact]
    public void AppendEnterUnticked_SendsTheTextAsTyped()
    {
        var (vm, sent, _) = MakeViewModel();
        var (window, bar, input) = ShowBar(vm);
        var appendEnter = bar.FindControl<CheckBox>("AppendEnterCheckBox")!;
        appendEnter.IsChecked.Should().BeTrue("running the command is the default");
        appendEnter.IsChecked = false;
        window.KeyTextInput("uptime");

        Press(window, PhysicalKey.Enter);

        sent.Should().Equal("uptime");
        input.Text.Should().BeEmpty();

        window.Close();
    }

    [AvaloniaFact]
    public void EnterInAnUntouchedBox_SendsNothing()
    {
        var (vm, sent, _) = MakeViewModel();
        var (window, _, _) = ShowBar(vm);

        Press(window, PhysicalKey.Enter);

        sent.Should().BeEmpty();

        window.Close();
    }

    [Fact]
    public async Task Send_DoesNothing_AndKeepsTheText_WhenBroadcastIsOff()
    {
        var (vm, sent, _) = MakeViewModel();
        vm.BroadcastEnabled = false;
        vm.BroadcastText = "uptime";

        await vm.SendBroadcastTextCommand.ExecuteAsync(null);

        sent.Should().BeEmpty();
        vm.BroadcastText.Should().Be("uptime");
    }

    [Fact]
    public async Task Send_KeepsTheText_WhenTheSendFails()
    {
        var (vm, _, sessions) = MakeViewModel();
        sessions.Setup(s => s.BroadcastInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("gone"));
        vm.BroadcastText = "uptime";

        var send = () => vm.SendBroadcastTextCommand.ExecuteAsync(null);

        await send.Should().ThrowAsync<IOException>();
        vm.BroadcastText.Should().Be("uptime");
    }

    [Fact]
    public async Task Send_KeepsWhatWasTypedWhileTheSendWasInFlight()
    {
        var (vm, _, sessions) = MakeViewModel();
        var inFlight = new TaskCompletionSource();
        sessions.Setup(s => s.BroadcastInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .Returns(inFlight.Task);
        vm.BroadcastText = "uptime";

        var send = vm.SendBroadcastTextCommand.ExecuteAsync(null);
        vm.BroadcastText = "df -h";
        inFlight.SetResult();
        await send;

        vm.BroadcastText.Should().Be("df -h");
    }

    [Fact]
    public async Task BroadcastCommand_SendsTextUnchanged_SoMacrosKeepControlOfEnter()
    {
        var (vm, sent, _) = MakeViewModel();

        await vm.BroadcastCommand.ExecuteAsync("uptime\r");

        sent.Should().Equal("uptime\r");
    }
}
