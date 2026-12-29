using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.McpBridge;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Serial;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Pre-connect warning on Linux when the distribution's FreeRDP is older than 3.33.1 (issue #811).
/// </summary>
public sealed class LinuxFreeRdpWarningTests
{
    private static readonly Version OldVersion = new(3, 15, 0);
    private static readonly Version CurrentVersion = new(3, 33, 1);

    private sealed class FakeComPortWatcher : IComPortWatcher
    {
        public IReadOnlyList<DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public void NonLinux_NeverWarns_EvenWithOldVersion()
    {
        var check = new LinuxFreeRdpVersionCheck(
            new AppSettings(), () => { }, isLinux: false, () => OldVersion, NullLogger<LinuxFreeRdpVersionCheck>.Instance);

        check.GetOldVersion().Should().BeNull();
        check.GetVersionRequiringWarning("rdp").Should().BeNull();
    }

    [Fact]
    public void Linux_WithCurrentOrMissingVersion_NeverWarns()
    {
        var current = new LinuxFreeRdpVersionCheck(
            new AppSettings(), () => { }, isLinux: true, () => CurrentVersion, NullLogger<LinuxFreeRdpVersionCheck>.Instance);
        var missing = new LinuxFreeRdpVersionCheck(
            new AppSettings(), () => { }, isLinux: true, () => null, NullLogger<LinuxFreeRdpVersionCheck>.Instance);

        current.GetVersionRequiringWarning("rdp").Should().BeNull();
        missing.GetVersionRequiringWarning("rdp").Should().BeNull();
    }

    [Fact]
    public void Linux_WithOldVersion_WarnsOnlyForRdp_UntilDismissedForGood()
    {
        var settings = new AppSettings();
        var saves = 0;
        var check = new LinuxFreeRdpVersionCheck(
            settings, () => saves++, isLinux: true, () => OldVersion, NullLogger<LinuxFreeRdpVersionCheck>.Instance);

        check.GetVersionRequiringWarning("ssh").Should().BeNull();
        check.GetVersionRequiringWarning("vnc").Should().BeNull();
        check.GetVersionRequiringWarning("rdp").Should().Be(OldVersion);
        check.GetVersionRequiringWarning("RDP").Should().Be(OldVersion);

        check.DismissForGood();
        check.DismissForGood();

        settings.DismissedOldFreeRdpWarning.Should().BeTrue();
        saves.Should().Be(1);
        check.GetVersionRequiringWarning("rdp").Should().BeNull();
    }

    [Fact]
    public void AppSettings_OmitsDismissFlagWhenFalse_AndRoundTripsWhenTrue()
    {
        var defaultJson = JsonSerializer.Serialize(new AppSettings());
        defaultJson.Should().NotContain("dismissedOldFreeRdpWarning");

        var savedJson = JsonSerializer.Serialize(new AppSettings { DismissedOldFreeRdpWarning = true });
        savedJson.Should().Contain("\"dismissedOldFreeRdpWarning\":true");
        JsonSerializer.Deserialize<AppSettings>(savedJson)!.DismissedOldFreeRdpWarning.Should().BeTrue();
    }

    private static (Window Owner, OldFreeRdpWarningDialog Dialog, Task<OldFreeRdpWarningResult?> Result) ShowDialog(
        Version installed)
    {
        var owner = new Window();
        owner.Show();
        var dialog = new OldFreeRdpWarningDialog(installed, LinuxFreeRdpVersionCheck.MinimumRecommended);
        var result = dialog.ShowDialog<OldFreeRdpWarningResult?>(owner);
        Dispatcher.UIThread.RunJobs();
        return (owner, dialog, result);
    }

    private static T Find<T>(OldFreeRdpWarningDialog dialog, string name) where T : Control => dialog.FindControl<T>(name)!;

    private static void Click(OldFreeRdpWarningDialog dialog, string button) =>
        Find<Button>(dialog, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [AvaloniaFact]
    public void Dialog_ShowsInstalledVersionMinimumAndDebianHint()
    {
        var (owner, dialog, _) = ShowDialog(OldVersion);

        Find<TextBlock>(dialog, "HeadlineLabel").Text.Should().Contain("3.15.0");
        Find<TextBlock>(dialog, "ExplanationLabel").Text.Should().Contain("3.33.1");
        Find<TextBlock>(dialog, "GuidanceLabel").Text.Should().Contain("trixie-backports");
        Find<CheckBox>(dialog, "DismissBox").IsChecked.Should().BeFalse();
        Find<Button>(dialog, "CancelButton").IsDefault.Should().BeTrue("Cancel should be the safe default");
        dialog.Close();
        owner.Close();
    }

    [AvaloniaFact]
    public async Task Dialog_Cancel_ReturnsNull_EvenWhenDismissChecked()
    {
        var (owner, dialog, result) = ShowDialog(OldVersion);
        Find<CheckBox>(dialog, "DismissBox").IsChecked = true;

        Click(dialog, "CancelButton");

        (await result).Should().BeNull();
        owner.Close();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dialog_ConnectAnyway_ReturnsDismissChoice(bool dismiss)
    {
        var (owner, dialog, result) = ShowDialog(OldVersion);
        Find<CheckBox>(dialog, "DismissBox").IsChecked = dismiss;

        Click(dialog, "ConnectButton");

        var answer = await result;
        answer.Should().Be(new OldFreeRdpWarningResult(Connect: true, DismissForGood: dismiss));
        owner.Close();
    }

    [Fact]
    public async Task ConnectionTree_CancellingPreConnectCheck_StopsBeforeConnectingWithNoError()
    {
        var profile = new ConnectionProfile { Id = Guid.NewGuid(), Name = "win", ProtocolId = "rdp" };
        var sessions = new Mock<ISessionManager>();
        var registry = new Mock<IProtocolRegistry>();
        var tree = new ConnectionTreeViewModel(Mock.Of<IProfileStore>(), sessions.Object, registry.Object, new FakeComPortWatcher());
        var errors = new List<string>();
        var connectingStarted = 0;
        tree.ErrorOccurred += (_, msg) => errors.Add(msg);
        tree.BeginConnecting = _ => { connectingStarted++; return Mock.Of<IDisposable>(); };
        tree.ConfirmBeforeConnect = _ => Task.FromResult(false);

        var node = new ConnectionNodeViewModel(profile, tree);
        await node.ConnectCommand.ExecuteAsync(null);

        sessions.Verify(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        connectingStarted.Should().Be(0);
        errors.Should().BeEmpty();
    }

    [Fact]
    public async Task ConnectionTree_Proceeding_ChecksOncePerConnectAcrossLoginRetries_AndCoversDirectAndReconnect()
    {
        var saved = new ConnectionProfile { Id = Guid.NewGuid(), Name = "win", ProtocolId = "rdp" };
        var quick = new ConnectionProfile { Id = Guid.NewGuid(), Name = "quick", ProtocolId = "rdp" };
        var sessions = new Mock<ISessionManager>();
        sessions.Setup(s => s.OpenAsync(saved.Id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CredentialFailureException(CredentialFailure.Missing));
        sessions.Setup(s => s.OpenWithLoginAsync(saved.Id, It.IsAny<TypedLogin>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IProtocolSession>());
        sessions.Setup(s => s.OpenDirectAsync(quick, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IProtocolSession>());

        var tree = new ConnectionTreeViewModel(Mock.Of<IProfileStore>(), sessions.Object, Mock.Of<IProtocolRegistry>(), new FakeComPortWatcher());
        var checkedProtocols = new List<string>();
        tree.ConfirmBeforeConnect = protocolId =>
        {
            checkedProtocols.Add(protocolId);
            return Task.FromResult(true);
        };
        tree.AskForLogin = _ => Task.FromResult<LoginPromptResult?>(
            new LoginPromptResult(new TypedLogin { Username = "alice", Password = "not-a-real-password" }, Save: false));

        await tree.ConnectNodeAsync(new ConnectionNodeViewModel(saved, tree));
        await tree.ConnectDirectAsync(quick);
        await tree.ConnectAgainAsync(saved, isSaved: true);

        checkedProtocols.Should().Equal("rdp", "rdp", "rdp");
    }

    [Fact]
    public async Task McpConnectionOpen_LogsWarningForOldFreeRdp_AndConnectsWithoutDialog()
    {
        var rdpProfile = new ConnectionProfile { Id = Guid.NewGuid(), Name = "win-rdp", ProtocolId = "rdp" };
        var sshProfile = new ConnectionProfile { Id = Guid.NewGuid(), Name = "linux-ssh", ProtocolId = "ssh" };
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([rdpProfile, sshProfile]);
        store.Setup(s => s.ResolveAsync(rdpProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(rdpProfile);
        store.Setup(s => s.ResolveAsync(sshProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(sshProfile);

        var rdpSession = new Mock<IProtocolSession>();
        rdpSession.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        rdpSession.SetupGet(s => s.Profile).Returns(rdpProfile);
        rdpSession.SetupGet(s => s.State).Returns(SessionState.Connected);

        var sshSession = new Mock<IProtocolSession>();
        sshSession.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        sshSession.SetupGet(s => s.Profile).Returns(sshProfile);
        sshSession.SetupGet(s => s.State).Returns(SessionState.Connected);

        var sessions = new Mock<ISessionManager>();
        sessions.Setup(s => s.OpenAsync(rdpProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(rdpSession.Object);
        sessions.Setup(s => s.OpenAsync(sshProfile.Id, It.IsAny<CancellationToken>())).ReturnsAsync(sshSession.Object);

        var gate = new Mock<IApprovalGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<McpAction>(), It.IsAny<ConnectionProfile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ApprovalDecision.ByPolicy("Allow"));

        var logger = new RecordingLogger<LinuxFreeRdpVersionCheck>();
        var check = new LinuxFreeRdpVersionCheck(
            new AppSettings(), () => { }, isLinux: true, () => OldVersion, logger);

        await using var service = new McpBridgeService(
            sessions.Object, store.Object, gate.Object, NullLogger<McpBridgeService>.Instance, freeRdpVersionCheck: check);

        await service.ConnectionOpenAsync(JsonSerializer.SerializeToElement(new { name = "linux-ssh" }), task: null, TestContext.Current.CancellationToken);
        logger.Entries.Should().BeEmpty("SSH does not use FreeRDP");

        await service.ConnectionOpenAsync(JsonSerializer.SerializeToElement(new { name = "win-rdp" }), task: null, TestContext.Current.CancellationToken);
        logger.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("win-rdp")
            && e.Message.Contains("3.15.0")
            && e.Message.Contains("3.33.1"));
    }
}
