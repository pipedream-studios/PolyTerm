using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers <see cref="ActionRegistry"/> (issue #449): the action IDs, what each action runs, and how its state follows the app.</summary>
public sealed class ActionRegistryTests : IDisposable
{
    private readonly ActionTestHost _host = new();
    private readonly MainViewModel _viewModel;
    private readonly ActionRegistry _registry;
    private readonly List<SessionTabViewModel> _tabs = [];

    public ActionRegistryTests()
    {
        _viewModel = ActionTestHost.MakeViewModel();
        _registry = new ActionRegistry(_viewModel, _host.Handlers);
    }

    public void Dispose()
    {
        foreach (var tab in _tabs) tab.Dispose(); // also stops any recording
        _host.Dispose();
    }

    private SessionTabViewModel OpenTab(bool sftp = false, bool graphical = false, string? sftpUnavailable = null)
    {
        var tab = ActionTestHost.MakeTab(sftp, graphical, sftpUnavailable);
        _tabs.Add(tab);
        _viewModel.Tabs.Add(tab);
        _viewModel.ActiveTab = tab;
        return tab;
    }

    private UiAction Action(string id) => _registry[id];

    private static readonly string[] RecordingVerbs = ["start", "pause", "resume", "stop"];
    private static readonly string[] OnlyStart = ["start"];

    private string[] VisibleRecordingActions() => RecordingVerbs
        .Where(verb => Action($"action.recording.{verb}").IsVisible)
        .ToArray();

    private (string Label, string ToolTip, string Glyph, string IconId, string? Color) Toggle()
    {
        var a = Action("action.recording.toggle");
        return (a.Label, a.ToolTip, a.Glyph, a.IconId, a.ColorKey);
    }

    [Fact]
    public void ActionIds_AreTheAgreedOnes()
    {
        // A public contract: toolbar layouts and icon sets name actions by these. Add to the list, but don't
        // rename or remove an ID that has shipped.
        _registry.Actions.Select(a => a.Id).Should().BeEquivalentTo(
        [
            "action.app.askBeforeQuitting", "action.app.exit", "action.broadcast.toggle", "action.connection.connect", "action.connection.new",
            "action.connection.quick", "action.folder.new", "action.help.about", "action.help.automaticUpdateChecks",
            "action.help.checkForUpdates", "action.help.logFolder", "action.help.removeEveryoneCopy",
            "action.import.mobaxterm", "action.import.mremoteng", "action.macros.manage", "action.macros.run",
            "action.mcp.policyAllow", "action.mcp.policyDeny",
            "action.mcp.policyPrompt", "action.mcp.rateLimit", "action.mcp.startApp", "action.multiview.toggle", "action.palette.open", "action.recording.pause",
            "action.recording.resume", "action.recording.start", "action.recording.stop", "action.recording.toggle",
            "action.session.ctrlAltDelete", "action.session.detached", "action.session.keepEndedTabs",
            "action.sftp.customiseToolbar",
            "action.sftp.delete", "action.sftp.download", "action.sftp.edit", "action.sftp.newFolder",
            "action.sftp.permissions", "action.sftp.refresh", "action.sftp.rename", "action.sftp.toggle",
            "action.sftp.up", "action.sftp.upload", "action.shell.new", "action.tab.close",
            "action.tab.moveLeft", "action.tab.moveRight", "action.tabGroup.moveLeft", "action.tabGroup.moveRight",
            "action.terminal.appearance", "action.terminal.copyOnSelect", "action.theme.dark", "action.theme.light",
            "action.theme.system", "action.toolbar.customise", "action.tree.toggle", "action.vault.bitwardenLogin",
            "action.vault.settings",
        ]);
    }

    [Fact]
    public void EveryAction_HasItsTextAndGlyph_AndItsIdAsItsIcon()
    {
        foreach (var action in _registry.Actions)
        {
            action.Label.Should().NotBeNullOrWhiteSpace(action.Id);
            action.ToolTip.Should().NotBeNullOrWhiteSpace(action.Id);
            action.Glyph.Should().NotBeNullOrWhiteSpace(action.Id);
            // The recording toggle shows the icon of the step it stands in for (see the recording tests).
            if (action.Id != "action.recording.toggle")
                action.IconId.Should().Be(action.Id, "an action's ID is its default icon ID");
        }
    }

    [Fact]
    public void AutomationIds_KeepTheThreeThatExisted_AndDeriveTheRest()
    {
        Action("action.connection.new").AutomationId.Should().Be("NewConnectionButton");
        Action("action.connection.quick").AutomationId.Should().Be("QuickConnectButton");
        Action("action.shell.new").AutomationId.Should().Be("NewLocalShellButton");
        Action("action.recording.toggle").AutomationId.Should().Be("ToolbarButton.action.recording.toggle");
    }

    [Theory]
    [InlineData("action.connection.new", "NewConnection")]
    [InlineData("action.connection.quick", "QuickConnect")]
    [InlineData("action.shell.new", "NewLocalShell")]
    [InlineData("action.sftp.toggle", "ToggleSftp")]
    [InlineData("action.recording.start", "StartRecording")]
    [InlineData("action.recording.stop", "StopRecording")]
    [InlineData("action.recording.pause", "ToggleRecordingPause")]
    [InlineData("action.recording.resume", "ToggleRecordingPause")]
    [InlineData("action.broadcast.toggle", "ToggleBroadcast")]
    [InlineData("action.multiview.toggle", "ToggleMultiview")]
    [InlineData("action.macros.manage", "ManageMacros")]
    [InlineData("action.folder.new", "NewFolder")]
    [InlineData("action.import.mremoteng", "ImportMRemoteNg")]
    [InlineData("action.import.mobaxterm", "ImportMobaXterm")]
    [InlineData("action.theme.dark", "ThemeDark")]
    [InlineData("action.theme.light", "ThemeLight")]
    [InlineData("action.theme.system", "ThemeSystem")]
    [InlineData("action.mcp.policyPrompt", "McpPolicyPrompt")]
    [InlineData("action.mcp.policyAllow", "McpPolicyAllow")]
    [InlineData("action.mcp.policyDeny", "McpPolicyDeny")]
    [InlineData("action.mcp.rateLimit", "McpRateLimit")]
    [InlineData("action.tree.toggle", "ToggleConnectionTree")]
    [InlineData("action.tab.close", "CloseActiveTab")]
    [InlineData("action.tab.moveLeft", "MoveTabLeft")]
    [InlineData("action.tab.moveRight", "MoveTabRight")]
    [InlineData("action.tabGroup.moveLeft", "MoveGroupLeft")]
    [InlineData("action.tabGroup.moveRight", "MoveGroupRight")]
    [InlineData("action.session.ctrlAltDelete", "SendCtrlAltDelete")]
    [InlineData("action.session.detached", "DetachedSessions")]
    [InlineData("action.palette.open", "CommandPalette")]
    [InlineData("action.terminal.appearance", "TerminalAppearance")]
    [InlineData("action.toolbar.customise", "CustomiseToolbar")]
    [InlineData("action.sftp.customiseToolbar", "CustomiseSftpToolbar")]
    [InlineData("action.terminal.copyOnSelect", "ToggleCopyOnSelect")]
    [InlineData("action.session.keepEndedTabs", "ToggleKeepEndedTabs")]
    [InlineData("action.app.askBeforeQuitting", "ToggleAskBeforeQuitting")]
    [InlineData("action.mcp.startApp", "ToggleStartForAgents")]
    [InlineData("action.vault.settings", "VaultSettings")]
    [InlineData("action.vault.bitwardenLogin", "VaultLogIn")]
    [InlineData("action.help.logFolder", "OpenLogFolder")]
    [InlineData("action.help.checkForUpdates", "CheckForUpdates")]
    [InlineData("action.help.automaticUpdateChecks", "ToggleAutomaticUpdateChecks")]
    [InlineData("action.help.removeEveryoneCopy", "RemoveEveryoneCopy")]
    [InlineData("action.help.about", "About")]
    [InlineData("action.app.exit", "Exit")]
    public void Command_RunsTheActionsHandler(string id, string handler)
    {
        Action(id).Command.Execute(null);

        _host.Ran.Should().Equal(handler);
    }

    [Fact]
    public void WithNoTab_RecordAndSftpAreDisabled()
    {
        VisibleRecordingActions().Should().Equal("start");
        Action("action.recording.start").IsEnabled.Should().BeFalse();
        Action("action.recording.stop").IsEnabled.Should().BeFalse();
        Action("action.recording.toggle").IsEnabled.Should().BeFalse();
        Action("action.sftp.customiseToolbar").IsEnabled.Should().BeFalse();
        Action("action.sftp.toggle").IsEnabled.Should().BeFalse("there is no session to browse (issue #463)");
        Action("action.sftp.toggle").ToolTip.Should().Be("Toggle SFTP Panel");
        Action("action.sftp.toggle").DisabledToolTip.Should().BeNull();
        Toggle().Should().Be(("Record", "Start Recording…", "⏺", "action.recording.start", "PolyTerm.Recording.Active"));
    }

    [Fact]
    public void Recording_ShowsPauseAndStop_ThenResumeAndStop_ThenRecordAgain()
    {
        var tab = OpenTab();
        VisibleRecordingActions().Should().Equal("start");
        Action("action.recording.start").IsEnabled.Should().BeTrue();

        _host.StartRecording(tab);
        VisibleRecordingActions().Should().Equal("pause", "stop");
        Action("action.recording.stop").IsEnabled.Should().BeTrue();
        Toggle().Should().Be(("Pause", "Pause Recording", "⏸", "action.recording.pause", (string?)null));

        tab.PauseRecording();
        VisibleRecordingActions().Should().Equal("resume", "stop");
        Action("action.recording.stop").IsEnabled.Should().BeTrue();
        Toggle().Should().Be(("Resume", "Resume Recording", "⏵", "action.recording.resume", "PolyTerm.Recording.Active"));

        tab.ResumeRecording();
        VisibleRecordingActions().Should().Equal("pause", "stop");

        tab.StopRecording();
        VisibleRecordingActions().Should().Equal("start");
        Action("action.recording.stop").IsEnabled.Should().BeFalse();
        Toggle().Should().Be(("Record", "Start Recording…", "⏺", "action.recording.start", "PolyTerm.Recording.Active"));
    }

    [Fact]
    public void RecordingToggle_RunsRecordPauseOrResume_ByState()
    {
        var tab = OpenTab();
        var toggle = Action("action.recording.toggle");

        toggle.Command.Execute(null);
        _host.StartRecording(tab);
        toggle.Command.Execute(null);
        tab.PauseRecording();
        toggle.Command.Execute(null);

        _host.Ran.Should().Equal("StartRecording", "ToggleRecordingPause", "ToggleRecordingPause");
    }

    [Fact]
    public void SwitchingTabs_ShowsTheNewTabsState_AndStopsFollowingTheOldOne()
    {
        var recording = OpenTab();
        _host.StartRecording(recording);
        var idle = OpenTab();

        VisibleRecordingActions().Should().Equal("start");
        recording.PauseRecording();
        VisibleRecordingActions().Should().Equal(OnlyStart, "a tab in the background doesn't change the toolbar");

        _viewModel.ActiveTab = recording;
        VisibleRecordingActions().Should().Equal("resume", "stop");

        _viewModel.ActiveTab = null;
        VisibleRecordingActions().Should().Equal("start");
        Action("action.recording.start").IsEnabled.Should().BeFalse();
        idle.CanOpenSftp.Should().BeFalse();
        Action("action.sftp.toggle").IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void Sftp_FollowsTheActiveTab_AndSaysWhyItIsDisabled()
    {
        var sftp = Action("action.sftp.toggle");

        OpenTab();
        sftp.IsEnabled.Should().BeFalse();
        sftp.ToolTip.Should().Be("Toggle SFTP Panel");
        sftp.DisabledToolTip.Should().BeNull();

        OpenTab(sftpUnavailable: "The server has no SFTP subsystem.");
        sftp.IsEnabled.Should().BeFalse();
        sftp.ToolTip.Should().Be("The server has no SFTP subsystem.");
        sftp.DisabledToolTip.Should().Be("The server has no SFTP subsystem.");
        sftp.ShowToolTipWhenDisabled.Should().BeTrue();

        OpenTab(sftp: true);
        sftp.IsEnabled.Should().BeTrue();
        sftp.ToolTip.Should().Be("Toggle SFTP Panel");
        sftp.DisabledToolTip.Should().BeNull();
    }

    [Fact]
    public void Broadcast_IsCheckedWhileItIsOn()
    {
        var broadcast = Action("action.broadcast.toggle");
        broadcast.IsChecked.Should().BeFalse();

        _viewModel.BroadcastEnabled = true;
        broadcast.IsChecked.Should().BeTrue();

        _viewModel.BroadcastEnabled = false;
        broadcast.IsChecked.Should().BeFalse();
    }

    [Fact]
    public void Tree_IsCheckedWhileTheConnectionTreeIsShown()
    {
        var tree = Action("action.tree.toggle");
        tree.IsChecked.Should().BeTrue(); // the tree is shown at start

        _viewModel.ConnectionTreeVisible = false;
        tree.IsChecked.Should().BeFalse();

        _viewModel.ConnectionTreeVisible = true;
        tree.IsChecked.Should().BeTrue();
    }

    [Fact]
    public void Sftp_IsCheckedWhileTheActiveTabsPanelIsOpen_AndFollowsTheActiveTab()
    {
        var sftp = Action("action.sftp.toggle");
        sftp.IsChecked.Should().BeFalse(); // no tab

        var first = OpenTab(sftp: true);
        sftp.IsChecked.Should().BeFalse();

        first.ToggleSftpPanel();
        sftp.IsChecked.Should().BeTrue();

        // A second tab has its own panel, closed.
        OpenTab(sftp: true);
        sftp.IsChecked.Should().BeFalse();

        _viewModel.ActiveTab = first;
        sftp.IsChecked.Should().BeTrue();

        first.ToggleSftpPanel();
        sftp.IsChecked.Should().BeFalse();
    }

    [Fact]
    public void StateChanges_RaisePropertyChanged()
    {
        var changed = new List<string?>();
        Action("action.broadcast.toggle").PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        _viewModel.BroadcastEnabled = true;

        changed.Should().Equal(nameof(UiAction.IsChecked));
    }

    [Fact]
    public void Detach_StopsFollowingTheViewModelAndItsTab()
    {
        var tab = OpenTab();
        _registry.Detach();

        _viewModel.BroadcastEnabled = true;
        _host.StartRecording(tab);

        Action("action.broadcast.toggle").IsChecked.Should().BeFalse();
        VisibleRecordingActions().Should().Equal("start");
    }

    [Fact]
    public void Palette_ListsTheSameEntriesInTheSameOrderAsBeforeTheRegistry()
    {
        _registry.PaletteCommands().Select(c => (c.Category, c.Title, c.Shortcut)).Should().Equal(
            ("Session", "New Connection…", null),
            ("Session", "Quick Connect…", "Ctrl+Shift+K"),
            ("Session", "New Local Shell", null),
            ("Session", "Toggle SFTP Panel", null),
            ("Session", "Start Recording…", null),
            ("Session", "Stop Recording", null),
            ("Session", "Pause/Resume Recording", null),
            ("Session", "Manage Macros…", null),
            ("Connections", "New Folder…", null),
            ("Import", "Import mRemoteNG…", null),
            ("Import", "Import MobaXterm…", null),
            ("Theme", "Theme: Dark", null),
            ("Theme", "Theme: Light", null),
            ("Theme", "Theme: System", null),
            ("MCP", "MCP Approval Policy: Prompt", null),
            ("MCP", "MCP Approval Policy: Allow", null),
            ("MCP", "MCP Approval Policy: Deny", null),
            ("MCP", "MCP Rate Limit…", null),
            ("View", "Toggle Connection Tree", null),
            ("View", "Toggle Multiview", null), // Added since (issue #607).
            ("Session", "Toggle Broadcast Mode", null),
            ("Session", "Close Active Tab", null),
            ("Help", "Check for Updates…", null)); // Added since (issue #687).
    }

    [Fact]
    public void Palette_OffersCtrlAltDelete_OnlyOnAGraphicalTab()
    {
        OpenTab();
        _registry.PaletteCommands().Select(c => c.Title).Should().NotContain("Send Ctrl+Alt+Delete");

        OpenTab(graphical: true);
        var entry = _registry.PaletteCommands().Single(c => c.Title == "Send Ctrl+Alt+Delete");
        entry.Execute();
        _host.Ran.Should().Equal("SendCtrlAltDelete");
    }

    [Fact]
    public void DarkLightAndSystem_LeaveThePalette_WhileTheThemeHasOneVariant()
    {
        string[] titles = ["Theme: Dark", "Theme: Light", "Theme: System"];

        _registry.SetAppearanceChoice(false);
        _registry.PaletteCommands().Select(c => c.Title).Should().NotContain(titles);
        Action("action.theme.dark").IsEnabled.Should().BeFalse();

        // Opening a tab mustn't bring them back.
        OpenTab();
        _registry.PaletteCommands().Select(c => c.Title).Should().NotContain(titles);

        _registry.SetAppearanceChoice(true);
        _registry.PaletteCommands().Select(c => c.Title).Should().Contain(titles);
    }

    [Fact]
    public void Palette_RunsDisabledActionsToo_LeavingTheHandlerToDecide()
    {
        // Record is disabled with no tab, but the palette has always listed it; the handler does nothing then.
        _registry.PaletteCommands().Single(c => c.Title == "Start Recording…").Execute();

        _host.Ran.Should().Equal("StartRecording");
    }

    [Fact]
    public void DefaultLayout_HasTheseButtons()
    {
        var layout = ToolbarLayout.Build(_registry, ToolbarLayout.DefaultMain);

        Describe(layout.Left).Should().Equal(
            "action.connection.new", "action.connection.quick", "action.shell.new", "separator",
            "action.sftp.toggle", "action.recording.start", "action.recording.pause", "action.recording.resume",
            "action.recording.stop", "separator", "action.multiview.toggle", "action.broadcast.toggle", "action.macros.manage");
        Describe(layout.Right).Should().Equal("action.app.exit");

        static IEnumerable<string> Describe(IEnumerable<object> items) =>
            items.Select(i => i is UiAction a ? a.Id : "separator");
    }

    [Fact]
    public void CustomiseSftpToolbar_IsEnabledOnlyWhileTheActiveTabsSftpPanelIsOpen()
    {
        var customise = Action("action.sftp.customiseToolbar");
        customise.IsEnabled.Should().BeFalse();

        var tab = OpenTab(sftp: true);
        customise.IsEnabled.Should().BeFalse();

        tab.ToggleSftpPanel();
        customise.IsEnabled.Should().BeTrue();

        OpenTab(sftp: true);
        customise.IsEnabled.Should().BeFalse();

        _viewModel.ActiveTab = tab;
        customise.IsEnabled.Should().BeTrue();
    }

    [Fact]
    public void AutomaticUpdateChecks_FollowTheirSetting_AndAreHiddenWhereTheyCannotBeMade()
    {
        var automatic = Action("action.help.automaticUpdateChecks");
        automatic.IsVisible.Should().BeFalse("nothing has said yet that this PolyTerm can check by itself");
        _registry.SetAutomaticUpdateChecks(true);
        (automatic.IsVisible, automatic.IsChecked).Should().Be((true, true));
        _registry.SetAutomaticUpdateChecks(false);
        (automatic.IsVisible, automatic.IsChecked).Should().Be((true, false));
        _registry.SetAutomaticUpdateChecks(null);
        automatic.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void RemovingTheCopyForEveryone_IsHiddenUntilThereIsOne()
    {
        var remove = Action("action.help.removeEveryoneCopy");
        remove.IsVisible.Should().BeFalse();
        _registry.SetEveryoneCopy(true);
        remove.IsVisible.Should().BeTrue();
        _registry.SetEveryoneCopy(false);
        remove.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void KeepEndedTabs_FollowsItsStateSetter()
    {
        var keep = Action("action.session.keepEndedTabs");
        keep.IsChecked.Should().BeFalse("it is off until chosen");
        _registry.SetKeepEndedTabs(true);
        keep.IsChecked.Should().BeTrue();
        _registry.SetKeepEndedTabs(false);
        keep.IsChecked.Should().BeFalse();
    }

    [Fact]
    public void AskBeforeQuitting_FollowsItsStateSetter()
    {
        var ask = Action("action.app.askBeforeQuitting");
        _registry.SetAskBeforeQuitting(true);
        ask.IsChecked.Should().BeTrue();
        _registry.SetAskBeforeQuitting(false);
        ask.IsChecked.Should().BeFalse();
    }

    [Fact]
    public void StartForAgents_FollowsItsStateSetter()
    {
        var start = Action("action.mcp.startApp");
        start.IsChecked.Should().BeFalse("it is off until chosen");
        _registry.SetStartForAgents(true);
        start.IsChecked.Should().BeTrue();
        _registry.SetStartForAgents(false);
        start.IsChecked.Should().BeFalse();
    }

    [Fact]
    public void Recording_IsDisabled_WhenTheActiveTabHasEnded()
    {
        var start = Action("action.recording.start");
        var toggle = Action("action.recording.toggle");

        var tab = OpenTab();
        start.IsEnabled.Should().BeTrue();
        toggle.IsEnabled.Should().BeTrue();

        tab.MarkEnded();

        start.IsEnabled.Should().BeFalse("an ended session produces no more output");
        toggle.IsEnabled.Should().BeFalse();
    }

    [Fact]
    public void CopyOnSelectAndBitwardenLogin_FollowStateSetters()
    {
        var copy = Action("action.terminal.copyOnSelect");
        copy.IsChecked.Should().BeFalse();
        _registry.SetCopyOnSelect(true);
        copy.IsChecked.Should().BeTrue();
        _registry.SetCopyOnSelect(false);
        copy.IsChecked.Should().BeFalse();

        var logIn = Action("action.vault.bitwardenLogin");
        logIn.IsVisible.Should().BeFalse();
        _registry.SetVaultLogIn("Bitwarden");
        logIn.IsVisible.Should().BeTrue();
        logIn.MenuText.Should().Be("_Bitwarden Login…");
        logIn.ToolTip.Should().Be("Bitwarden Login…");
        _registry.SetVaultLogIn(null);
        logIn.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void Shortcuts_ParseIntoKeyGestures_AndMenuTextFallsBackCleanly()
    {
        Action("action.connection.quick").Gesture.Should().Be(Avalonia.Input.KeyGesture.Parse("Ctrl+Shift+K"));
        Action("action.palette.open").Gesture.Should().Be(Avalonia.Input.KeyGesture.Parse("Ctrl+Shift+P"));
        Action("action.app.exit").Gesture.Should().BeNull();

        Action("action.connection.quick").MenuText.Should().Be("_Quick Connect…");
        Action("action.folder.new").MenuText.Should().Be("New Folder…");
        Action("action.recording.toggle").MenuText.Should().Be("Record");
    }
}
