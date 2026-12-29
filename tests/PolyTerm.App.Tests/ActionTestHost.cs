using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.Engine;

namespace PolyTerm.App.Tests;

/// <summary>What the action registry and toolbar tests stand on: handlers that note which one ran, a main view model, and fake tabs.</summary>
internal sealed class ActionTestHost : IDisposable
{
    private readonly List<string> _recordings = [];

    /// <summary>The <see cref="ActionHandlers"/> property names, in the order they ran.</summary>
    public List<string> Ran { get; } = [];

    public ActionHandlers Handlers => new()
    {
        NewConnection = Note(nameof(ActionHandlers.NewConnection)),
        QuickConnect = Note(nameof(ActionHandlers.QuickConnect)),
        NewLocalShell = Note(nameof(ActionHandlers.NewLocalShell)),
        ToggleSftp = Note(nameof(ActionHandlers.ToggleSftp)),
        StartRecording = Note(nameof(ActionHandlers.StartRecording)),
        StopRecording = Note(nameof(ActionHandlers.StopRecording)),
        ToggleRecordingPause = Note(nameof(ActionHandlers.ToggleRecordingPause)),
        ToggleBroadcast = Note(nameof(ActionHandlers.ToggleBroadcast)),
        ToggleMultiview = Note(nameof(ActionHandlers.ToggleMultiview)),
        ManageMacros = Note(nameof(ActionHandlers.ManageMacros)),
        NewFolder = Note(nameof(ActionHandlers.NewFolder)),
        ImportMRemoteNg = Note(nameof(ActionHandlers.ImportMRemoteNg)),
        ImportMobaXterm = Note(nameof(ActionHandlers.ImportMobaXterm)),
        ThemeDark = Note(nameof(ActionHandlers.ThemeDark)),
        ThemeLight = Note(nameof(ActionHandlers.ThemeLight)),
        ThemeSystem = Note(nameof(ActionHandlers.ThemeSystem)),
        McpPolicyPrompt = Note(nameof(ActionHandlers.McpPolicyPrompt)),
        McpPolicyAllow = Note(nameof(ActionHandlers.McpPolicyAllow)),
        McpPolicyDeny = Note(nameof(ActionHandlers.McpPolicyDeny)),
        McpRateLimit = Note(nameof(ActionHandlers.McpRateLimit)),
        ToggleConnectionTree = Note(nameof(ActionHandlers.ToggleConnectionTree)),
        CloseActiveTab = Note(nameof(ActionHandlers.CloseActiveTab)),
        MoveTabLeft = Note(nameof(ActionHandlers.MoveTabLeft)),
        MoveTabRight = Note(nameof(ActionHandlers.MoveTabRight)),
        MoveGroupLeft = Note(nameof(ActionHandlers.MoveGroupLeft)),
        MoveGroupRight = Note(nameof(ActionHandlers.MoveGroupRight)),
        SendCtrlAltDelete = Note(nameof(ActionHandlers.SendCtrlAltDelete)),
        DetachedSessions = Note(nameof(ActionHandlers.DetachedSessions)),
        CommandPalette = Note(nameof(ActionHandlers.CommandPalette)),
        TerminalAppearance = Note(nameof(ActionHandlers.TerminalAppearance)),
        CustomiseToolbar = Note(nameof(ActionHandlers.CustomiseToolbar)),
        CustomiseSftpToolbar = Note(nameof(ActionHandlers.CustomiseSftpToolbar)),
        ToggleCopyOnSelect = Note(nameof(ActionHandlers.ToggleCopyOnSelect)),
        ToggleKeepEndedTabs = Note(nameof(ActionHandlers.ToggleKeepEndedTabs)),
        ToggleAskBeforeQuitting = Note(nameof(ActionHandlers.ToggleAskBeforeQuitting)),
        ToggleStartForAgents = Note(nameof(ActionHandlers.ToggleStartForAgents)),
        CheckForUpdates = Note(nameof(ActionHandlers.CheckForUpdates)),
        ToggleAutomaticUpdateChecks = Note(nameof(ActionHandlers.ToggleAutomaticUpdateChecks)),
        RemoveEveryoneCopy = Note(nameof(ActionHandlers.RemoveEveryoneCopy)),
        VaultSettings = Note(nameof(ActionHandlers.VaultSettings)),
        VaultLogIn = Note(nameof(ActionHandlers.VaultLogIn)),
        OpenLogFolder = Note(nameof(ActionHandlers.OpenLogFolder)),
        About = Note(nameof(ActionHandlers.About)),
        Exit = Note(nameof(ActionHandlers.Exit)),
    };

    private Action Note(string handler) => () => Ran.Add(handler);

    public static MainViewModel MakeViewModel()
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var ports = Mock.Of<IComPortWatcher>(w => w.CurrentPorts == Array.Empty<PolyTerm.Protocols.Serial.DetectedComPort>());
        var tree = new ConnectionTreeViewModel(store.Object, Mock.Of<ISessionManager>(), Mock.Of<IProtocolRegistry>(), ports);
        return new MainViewModel(Mock.Of<ISessionManager>(), tree);
    }

    /// <summary>A tab on a connected terminal session, optionally with SFTP or a graphical desktop.</summary>
    public static SessionTabViewModel MakeTab(bool sftp = false, bool graphical = false, string? sftpUnavailable = null,
        IFileTransferChannel? files = null)
    {
        var session = new Mock<IProtocolSession>();
        session.SetupGet(s => s.SessionId).Returns(Guid.NewGuid());
        session.SetupGet(s => s.Profile).Returns(new ConnectionProfile { Name = "test-session", ProtocolId = "ssh" });
        session.SetupGet(s => s.State).Returns(SessionState.Connected);
        session.SetupGet(s => s.Terminal).Returns(Mock.Of<ITerminalChannel>());
        session.SetupGet(s => s.FileTransfer).Returns(files ?? (sftp ? Mock.Of<IFileTransferChannel>() : null));
        session.SetupGet(s => s.FileTransferUnavailableReason).Returns(sftpUnavailable);
        session.SetupGet(s => s.Framebuffer).Returns(graphical ? Mock.Of<IFramebufferChannel>() : null);
        return new SessionTabViewModel(session.Object);
    }

    /// <summary>Starts a real recording on <paramref name="tab"/>, to a temporary file this deletes when disposed.</summary>
    public void StartRecording(SessionTabViewModel tab)
    {
        var path = Path.Combine(Path.GetTempPath(), $"polyterm-test-{Guid.NewGuid():N}.log");
        _recordings.Add(path);
        tab.StartRecording(path, asciicast: false);
    }

    public void Dispose()
    {
        foreach (var path in _recordings)
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
