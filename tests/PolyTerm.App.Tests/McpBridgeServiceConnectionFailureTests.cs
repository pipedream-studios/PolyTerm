using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers what the window shows for a <c>connection_open</c> from MCP (issue #358): the connection in progress in
/// the status bar, and a failed one in the error banner, which used to show nothing at all.
/// </summary>
public sealed class McpBridgeServiceConnectionFailureTests
{
    private const string Error = "Connection failed to establish within 30000 milliseconds";
    private const string BannerText = "MCP: couldn't connect to 'web': " + Error;

    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private sealed record Harness(McpBridgeService Service, MainViewModel Vm, Mock<ISessionManager> Sessions,
                                  Mock<IApprovalGate> Gate, ConnectionProfile Profile)
    {
        public Task<object> OpenAsync(CancellationToken? ct = null, string name = "web") =>
            Service.ConnectionOpenAsync(JsonSerializer.SerializeToElement(new { name }), task: null, ct ?? TestContext.Current.CancellationToken);

        public void OpenThrows(Exception ex) =>
            Sessions.Setup(s => s.OpenAsync(Profile.Id, It.IsAny<CancellationToken>())).ThrowsAsync(ex);

        /// <summary>Raises <see cref="ISessionManager.SessionOpened"/>, as a successful connect does.</summary>
        public void RaiseSessionOpened()
        {
            var session = new Mock<IProtocolSession>();
            session.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
            session.SetupGet(s => s.Profile).Returns(Profile);
            session.SetupGet(s => s.State).Returns(SessionState.Connected);
            session.SetupGet(s => s.Terminal).Returns(Mock.Of<ITerminalChannel>());
            Sessions.Raise(s => s.SessionOpened += null, Sessions.Object, new SessionEventArgs { Session = session.Object });
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Harness Create()
    {
        var profile = new ConnectionProfile { Id = Guid.NewGuid(), Name = "web", ProtocolId = "ssh" };
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([profile]);
        store.Setup(s => s.ResolveAsync(profile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(profile);
        var sessions = new Mock<ISessionManager>();
        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));
        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find(It.IsAny<string>())).Returns((IProtocolDescriptor?)null);

        var reporter = new McpConnectionReporter();
        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, new FakeComPortWatcher());
        var vm = new MainViewModel(sessions.Object, tree, reporter);
        var service = new McpBridgeService(sessions.Object, store.Object, gate.Object, NullLogger<McpBridgeService>.Instance, reporter: reporter);
        return new Harness(service, vm, sessions, gate, profile);
    }

    [AvaloniaFact]
    public async Task FailedConnect_ShowsInTheErrorBanner_AndStillReachesTheClient()
    {
        var h = Create();
        h.OpenThrows(new InvalidOperationException(Error));

        var act = () => h.OpenAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(Error, "the client gets the error unchanged");
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectionError.Should().Be(BannerText);
        h.Vm.HasConnectingStatus.Should().BeFalse();
    }

    [AvaloniaTheory]
    [InlineData(CredentialFailure.Missing)]
    [InlineData(CredentialFailure.Rejected)]
    public async Task MissingOrRejectedLogin_ReachesTheClient_WithoutAskingForOne(CredentialFailure failure)
    {
        var h = Create();
        var asked = 0;
        h.Vm.ConnectionTree.AskForLogin = _ =>
        {
            asked++;
            return Task.FromResult<LoginPromptResult?>(
                new LoginPromptResult(new TypedLogin { Username = "alice", Password = "not-a-real-password" }, Save: true));
        };
        h.OpenThrows(new CredentialFailureException(failure));

        var act = () => h.OpenAsync();

        (await act.Should().ThrowAsync<CredentialFailureException>()).Which.Failure.Should().Be(failure);
        Dispatcher.UIThread.RunJobs();
        asked.Should().Be(0, "no one is necessarily there to answer a dialog an agent caused (issue #412)");
        h.Sessions.Verify(s => s.OpenWithLoginAsync(It.IsAny<Guid>(), It.IsAny<TypedLogin>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Vm.ConnectionError.Should().Be($"MCP: couldn't connect to 'web': {new CredentialFailureException(failure).Message}");
    }

    [AvaloniaFact]
    public async Task LockedVault_ReachesTheClient_WithoutOfferingToUnlock()
    {
        var h = Create();
        var offered = 0;
        h.Vm.ConnectionTree.FixVault = _ =>
        {
            offered++;
            return Task.FromResult(true);
        };
        h.OpenThrows(new VaultUnavailableException(VaultProblem.Locked, "Bitwarden vault is not unlocked."));

        var act = () => h.OpenAsync();

        (await act.Should().ThrowAsync<VaultUnavailableException>()).WithMessage("Bitwarden vault is not unlocked.");
        Dispatcher.UIThread.RunJobs();
        offered.Should().Be(0, "no one is necessarily there to answer a dialog an agent caused (issue #490)");
        h.Sessions.Verify(s => s.OpenAsync(h.Profile.Id, It.IsAny<CancellationToken>()), Times.Once);
        h.Vm.ConnectionError.Should().Be("MCP: couldn't connect to 'web': Bitwarden vault is not unlocked.");
    }

    [AvaloniaFact]
    public async Task ConnectInProgress_ShowsInTheStatusBar_UntilItFinishes()
    {
        var h = Create();
        var connect = new TaskCompletionSource<IProtocolSession>();
        h.Sessions.Setup(s => s.OpenAsync(h.Profile.Id, It.IsAny<CancellationToken>())).Returns(connect.Task);

        var open = h.OpenAsync();
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectingStatus.Should().Be("Connecting to web…");

        var session = new Mock<IProtocolSession>();
        session.SetupGet(s => s.Profile).Returns(h.Profile);
        connect.SetResult(session.Object);
        await open;
        Dispatcher.UIThread.RunJobs();

        h.Vm.HasConnectingStatus.Should().BeFalse();
        h.Vm.ConnectionError.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task DeniedOpen_ShowsNothing_BecauseNoConnectionWasTried()
    {
        var h = Create();
        h.Gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Deny"));
        var statusChanges = 0;
        h.Vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.ConnectingStatus)) statusChanges++; };

        var act = () => h.OpenAsync();

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectionError.Should().BeNull();
        statusChanges.Should().Be(0);
    }

    [AvaloniaFact]
    public async Task UnknownName_ShowsNothing()
    {
        var h = Create();

        var act = () => h.OpenAsync(name: "no-such-connection");

        await act.Should().ThrowAsync<Exception>();
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectionError.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task CancelledByTheBridgeStopping_ShowsNoError_AndClearsTheStatusBar()
    {
        var h = Create();
        using var cts = new CancellationTokenSource();
        h.Sessions.Setup(s => s.OpenAsync(h.Profile.Id, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken ct) =>
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
                return null!;
            });

        var act = () => h.OpenAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectionError.Should().BeNull();
        h.Vm.HasConnectingStatus.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task CancellationFromInsideTheConnect_IsAFailure_AndShows()
    {
        var h = Create();
        h.OpenThrows(new OperationCanceledException(Error));

        var act = () => h.OpenAsync();

        await act.Should().ThrowAsync<OperationCanceledException>();
        Dispatcher.UIThread.RunJobs();
        h.Vm.ConnectionError.Should().Be(BannerText);
    }

    [AvaloniaFact]
    public async Task McpError_StaysThroughALaterSuccessfulConnection_UntilDismissed()
    {
        var h = Create();
        h.OpenThrows(new InvalidOperationException(Error));
        await ((Func<Task>)(() => h.OpenAsync())).Should().ThrowAsync<InvalidOperationException>();
        Dispatcher.UIThread.RunJobs();

        h.RaiseSessionOpened();

        h.Vm.ConnectionError.Should().Be(BannerText);
        h.Vm.DismissErrorCommand.Execute(null);
        h.Vm.ConnectionError.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task AnErrorThatReplacesAnMcpOne_IsClearedByASuccessfulConnection_AsBefore()
    {
        var h = Create();
        h.OpenThrows(new InvalidOperationException(Error));
        await ((Func<Task>)(() => h.OpenAsync())).Should().ThrowAsync<InvalidOperationException>();
        Dispatcher.UIThread.RunJobs();

        h.Vm.ConnectionError = "Could not parse a host from that input.";
        h.RaiseSessionOpened();

        h.Vm.ConnectionError.Should().BeNull();
    }
}
