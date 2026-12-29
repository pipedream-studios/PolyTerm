using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers the New Connection dialog when an agent filled it in (issue #196), and the gate that shows it.</summary>
[Collection("AppSettings")]
public sealed class NewConnectionAgentDraftTests
{
    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private static readonly ConnectionProfile Folder = new()
    {
        Name = "Lab", IsFolder = true, Host = "from.folder", Credential = new CredentialReference("vault", "item"),
    };

    private static readonly NewConnectionDraft Draft =
        new("ssh", "web1", "10.0.0.5", 2222, "root", Folder.Id, "Lab", "/keys/id");

    private readonly List<ConnectionProfile> _saved = [];

    /// <summary>Set to make saving wait, as for a slow keychain.</summary>
    private TaskCompletionSource? _saving;

    private NewConnectionViewModel ViewModel(NewConnectionDraft? draft)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Folder]);
        store.Setup(s => s.SaveAsync(It.IsAny<ConnectionProfile>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionProfile p, CancellationToken _) =>
            {
                if (_saving is not null) await _saving.Task;
                _saved.Add(p);
                return p;
            });
        var registry = NewConnectionDraftTests.Protocols("ssh", "serial");
        var tree = new ConnectionTreeViewModel(store.Object, Mock.Of<ISessionManager>(), registry, new FakeComPortWatcher());
        return new NewConnectionViewModel(store.Object, tree, registry, draft: draft);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        condition().Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task FillsTheDialogIn_AndSavesWithoutALoginOrInheritance()
    {
        var vm = ViewModel(Draft);
        await UntilAsync(() => vm.SelectedFolder?.Id == Folder.Id);

        vm.IsAgentDraft.Should().BeTrue();
        vm.AgentDraftNote.Should().Contain("folder (Lab)").And.Contain("private key file (/keys/id)");
        vm.WindowTitle.Should().StartWith("New ");
        await vm.SaveCommand.ExecuteAsync(null);

        var saved = _saved.Should().ContainSingle().Subject;
        vm.SavedProfile.Should().BeSameAs(saved);
        (saved.Name, saved.ProtocolId, saved.Host, saved.Port, saved.ParentId).Should().Be(("web1", "ssh", "10.0.0.5", 2222, Folder.Id));
        saved.Settings["username"].GetString().Should().Be("root");
        saved.Settings["privateKeyPath"].GetString().Should().Be("/keys/id");
        saved.Inherit.Should().Be(InheritanceMask.None);
        saved.Credential.Should().BeNull("the folder's login is only used if the user ticks it");
    }

    [AvaloniaFact]
    public void Serial_TakesTheHostAsItsPort()
    {
        var vm = ViewModel(new NewConnectionDraft("serial", "switch", "COM3"));

        vm.SerialPortName.Should().Be("COM3");
        vm.AgentDraftNote.Should().Contain("serial port");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Enter_SavesOnlyWhatTheUserTyped(bool byAgent)
    {
        var vm = ViewModel(byAgent ? Draft : null);
        (vm.Name, vm.Host) = ("web1", "10.0.0.5");
        var window = new NewConnectionWindow { DataContext = vm };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);

        if (byAgent)
        {
            Dispatcher.UIThread.RunJobs();
            vm.SaveCommand.ExecutionTask.Should().BeNull();
            window.Close();
        }
        else
        {
            await UntilAsync(() => vm.Saved);
        }
    }

    [AvaloniaFact]
    public async Task TheGate_ReturnsWhatWasSaved_OrNullIfClosed()
    {
        var owner = new Window();
        owner.Show();

        var vm = ViewModel(Draft);
        var shown = ApprovalGateService.ShowNewConnectionAsync(new NewConnectionWindow { DataContext = vm }, owner, CancellationToken.None);
        await vm.SaveCommand.ExecuteAsync(null);
        (await shown).Should().BeSameAs(_saved.Single());

        var closing = new NewConnectionWindow { DataContext = ViewModel(Draft) };
        shown = ApprovalGateService.ShowNewConnectionAsync(closing, owner, CancellationToken.None);
        closing.Close();
        (await shown).Should().BeNull();
    }

    [AvaloniaFact]
    public async Task Cancelling_ClosesTheDialog_ButAConnectionBeingSavedIsStillReported()
    {
        var owner = new Window();
        owner.Show();

        using var first = new CancellationTokenSource();
        var shown = ApprovalGateService.ShowNewConnectionAsync(new NewConnectionWindow { DataContext = ViewModel(Draft) }, owner, first.Token);
        await first.CancelAsync();
        await FluentActions.Awaiting(() => shown).Should().ThrowAsync<OperationCanceledException>();
        _saved.Should().BeEmpty();

        _saving = new TaskCompletionSource();
        using var second = new CancellationTokenSource();
        var vm = ViewModel(Draft);
        var window = new NewConnectionWindow { DataContext = vm };
        var closed = false;
        window.Closed += (_, _) => closed = true;
        shown = ApprovalGateService.ShowNewConnectionAsync(window, owner, second.Token);
        vm.SaveCommand.Execute(null);
        await second.CancelAsync();
        await UntilAsync(() => closed);
        shown.IsCompleted.Should().BeFalse();
        _saving.SetResult();
        (await shown).Should().BeSameAs(_saved.Single());
    }

    [Theory]
    [InlineData("Deny", false)]
    [InlineData("Prompt", true)]
    [InlineData("Allow", true)]
    public async Task ThePolicy_CanRefuse_ButNeverSkipsTheDialog(string policy, bool asks)
    {
        var before = App.Settings.McpApprovalPolicy;
        App.Settings.McpApprovalPolicy = policy;
        try
        {
            var asked = false;
            var gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance,
                (_, _, _, _) => throw new InvalidOperationException("wrong dialog"),
                (_, _) => { asked = true; return Task.FromResult((ApprovalDecision.ByUser(false), (ConnectionProfile?)null)); });

            var (decision, saved) = await gate.AskForConnectionAsync(Draft, TestContext.Current.CancellationToken);

            asked.Should().Be(asks);
            saved.Should().BeNull();
            decision.Prompted.Should().Be(asks);
        }
        finally { App.Settings.McpApprovalPolicy = before; }
    }

    [Fact]
    public async Task TheDialog_WaitsForAnOpenApprovalPrompt()
    {
        var before = App.Settings.McpApprovalPolicy;
        App.Settings.McpApprovalPolicy = "Prompt";
        try
        {
            var prompt = new TaskCompletionSource<ApprovalDecision>();
            var asked = false;
            var gate = new ApprovalGateService(NullLogger<ApprovalGateService>.Instance, (_, _, _, _) => prompt.Task,
                (_, _) => { asked = true; return Task.FromResult((ApprovalDecision.ByUser(false), (ConnectionProfile?)null)); });

            var open = gate.CheckAsync(McpAction.TerminalExecute, new ConnectionProfile { Name = "box" }, "ls", TestContext.Current.CancellationToken);
            var create = gate.AskForConnectionAsync(Draft, TestContext.Current.CancellationToken);
            asked.Should().BeFalse();

            prompt.SetResult(ApprovalDecision.ByUser(true));
            await open;
            await create;
            asked.Should().BeTrue();
        }
        finally { App.Settings.McpApprovalPolicy = before; }
    }
}
