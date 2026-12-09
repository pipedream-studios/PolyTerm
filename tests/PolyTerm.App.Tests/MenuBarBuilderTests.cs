using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers building the menu bar from <see cref="ActionRegistry"/> via <see cref="MenuBarLayout"/> and <see cref="MenuBarBuilder"/> (issue #529).</summary>
public sealed class MenuBarBuilderTests : IDisposable
{
    private readonly ActionTestHost _host = new();
    private readonly MainViewModel _viewModel;
    private readonly ActionRegistry _registry;
    private readonly List<SessionTabViewModel> _tabs = [];
    private readonly List<(string Key, string? Parameter)> _customCalls = [];

    public MenuBarBuilderTests()
    {
        _viewModel = ActionTestHost.MakeViewModel();
        _registry = new ActionRegistry(_viewModel, _host.Handlers);
    }

    public void Dispose()
    {
        foreach (var tab in _tabs) tab.Dispose();
        _host.Dispose();
    }

    private Menu BuildDefault(Action<string, MenuItem>? fillSlot = null)
    {
        var menu = new Menu();
        MenuBarBuilder.Populate(menu, _registry, MenuBarLayout.Default,
            onCustom: (key, param) => _customCalls.Add((key, param)),
            fillSlot: fillSlot);
        return menu;
    }

    private SessionTabViewModel OpenTab(bool sftp = false, bool graphical = false, string? sftpUnavailable = null)
    {
        var tab = ActionTestHost.MakeTab(sftp, graphical, sftpUnavailable);
        _tabs.Add(tab);
        _viewModel.Tabs.Add(tab);
        _viewModel.ActiveTab = tab;
        return tab;
    }

    private static MenuItem TopMenu(Menu menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == header);

    private static MenuItem FindItem(Menu menu, string topHeader, string itemHeader) =>
        TopMenu(menu, topHeader).Items.OfType<MenuItem>().Single(i => (string?)i.Header == itemHeader);

    private static IEnumerable<string> Describe(ItemCollection items) =>
        items.Select(i => i is Separator ? "---" : (string)((MenuItem)i!).Header!);

    [AvaloniaFact]
    public void DefaultMenuBar_HasTheExpectedTopLevelMenusItemsAndAccessKeys()
    {
        var menu = BuildDefault();

        Describe(menu.Items).Should().Equal("_File", "_Session", "_Macros", "_MCP", "_View", "_Help");

        Describe(TopMenu(menu, "_File").Items).Should().Equal(
            "_Quick Connect…", "---", "_New Connection", "---", "_Import", "---", "E_xit");

        Describe(FindItem(menu, "_File", "_New Connection").Items).Should().Equal(
            "_SSH…", "_Local Shell", "---", "_RDP…", "_VNC…", "Se_rial…", "_Telnet…",
            "Rlo_gin…", "Ra_w TCP…", "_HTTP…", "HTTP_S…");

        Describe(FindItem(menu, "_File", "_Import").Items).Should().Equal(
            "_mRemoteNG (confCons.xml)…", "Moba_Xterm (.mxtsessions)…");

        Describe(TopMenu(menu, "_Session").Items).Should().Equal(
            "Start _Recording…", "_Pause Recording", "_Resume Recording", "Stop _Recording", "---",
            "Toggle _SFTP Panel", "Send Ctrl+Alt+Delete", "---", "_Detached Sessions…");

        Describe(TopMenu(menu, "_Macros").Items).Should().Equal("_Manage Macros…");

        Describe(TopMenu(menu, "_MCP").Items).Should().Equal("Default Approval Policy", "_Rate Limit…");
        Describe(FindItem(menu, "_MCP", "Default Approval Policy").Items).Should().Equal(
            "_Prompt (default)", "_Allow", "_Deny");

        Describe(TopMenu(menu, "_View").Items).Should().Equal(
            "_Command Palette…", "---", "_Connection Tree", "_SFTP Sidebar", "---",
            "_Theme", "Terminal _Appearance…", "Customise Tool_bar…", "Customise SFTP Toolbar…",
            "C_opy on Select", "_Vault Provider…", "_Bitwarden Login…");

        Describe(TopMenu(menu, "_Help").Items).Should().Equal(
            "Open _Log Folder", "---", "_About PolyTerm");
    }

    [AvaloniaFact]
    public void RegistryMenuItems_RunTheirActionHandlers_AndCarryTheirActionIds()
    {
        var menu = BuildDefault();

        var quick = FindItem(menu, "_File", "_Quick Connect…");
        var macros = FindItem(menu, "_Macros", "_Manage Macros…");
        var detached = FindItem(menu, "_Session", "_Detached Sessions…");
        var palette = FindItem(menu, "_View", "_Command Palette…");
        var about = FindItem(menu, "_Help", "_About PolyTerm");
        var exit = FindItem(menu, "_File", "E_xit");

        MenuBarBuilder.GetActionId(quick).Should().Be("action.connection.quick");
        MenuBarBuilder.GetActionId(exit).Should().Be("action.app.exit");
        MenuBarBuilder.GetActionId(about).Should().Be("action.help.about");
        MenuBarBuilder.GetActionId(TopMenu(menu, "_File")).Should().BeNull();

        quick.Command!.Execute(null);
        macros.Command!.Execute(null);
        detached.Command!.Execute(null);
        palette.Command!.Execute(null);
        about.Command!.Execute(null);
        exit.Command!.Execute(null);

        _host.Ran.Should().Equal("QuickConnect", "ManageMacros", "DetachedSessions", "CommandPalette", "About", "Exit");
    }

    [AvaloniaFact]
    public void ProtocolSubmenuEntries_StayMenuOnly_AndPassTheirProtocolId()
    {
        var menu = BuildDefault();
        var newConn = FindItem(menu, "_File", "_New Connection");
        var rdp = newConn.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "_RDP…");
        var localShell = newConn.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "_Local Shell");

        MenuBarBuilder.GetActionId(rdp).Should().BeNull();
        rdp.Tag.Should().Be("rdp");
        MenuBarBuilder.GetActionId(localShell).Should().Be("action.shell.new");

        rdp.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, rdp));
        localShell.Command!.Execute(null);

        _customCalls.Should().Equal((MenuBarLayout.NewConnectionProtocol, "rdp"));
        _host.Ran.Should().Equal("NewLocalShell");
    }

    [AvaloniaFact]
    public void EnabledStateAndToolTip_FollowTheActionRegistry_AcrossBothSftpMenuItems()
    {
        var menu = BuildDefault();
        var sessionSftp = FindItem(menu, "_Session", "Toggle _SFTP Panel");
        var viewSftp = FindItem(menu, "_View", "_SFTP Sidebar");
        var ctrlAltDel = FindItem(menu, "_Session", "Send Ctrl+Alt+Delete");
        var customiseSftp = FindItem(menu, "_View", "Customise SFTP Toolbar…");

        sessionSftp.IsEnabled.Should().BeFalse();
        viewSftp.IsEnabled.Should().BeFalse();
        ctrlAltDel.IsEnabled.Should().BeFalse();
        customiseSftp.IsEnabled.Should().BeFalse();
        ToolTip.GetShowOnDisabled(sessionSftp).Should().BeTrue();
        ToolTip.GetShowOnDisabled(viewSftp).Should().BeTrue();

        OpenTab(sftpUnavailable: "No SFTP on this server.");
        Dispatcher.UIThread.RunJobs();
        sessionSftp.IsEnabled.Should().BeFalse();
        viewSftp.IsEnabled.Should().BeFalse();
        ToolTip.GetTip(sessionSftp).Should().Be("No SFTP on this server.");
        ToolTip.GetTip(viewSftp).Should().Be("No SFTP on this server.");

        var sftpTab = OpenTab(sftp: true, graphical: true);
        Dispatcher.UIThread.RunJobs();
        sessionSftp.IsEnabled.Should().BeTrue();
        viewSftp.IsEnabled.Should().BeTrue();
        ctrlAltDel.IsEnabled.Should().BeTrue();
        customiseSftp.IsEnabled.Should().BeFalse();
        ToolTip.GetTip(sessionSftp).Should().Be("Toggle SFTP Panel");

        sftpTab.ToggleSftpPanel();
        Dispatcher.UIThread.RunJobs();
        customiseSftp.IsEnabled.Should().BeTrue();
    }

    [AvaloniaFact]
    public void RecordingItems_KeepStartAndStopVisible_AndFollowRecordingState()
    {
        var menu = BuildDefault();
        var start = FindItem(menu, "_Session", "Start _Recording…");
        var pause = FindItem(menu, "_Session", "_Pause Recording");
        var resume = FindItem(menu, "_Session", "_Resume Recording");
        var stop = FindItem(menu, "_Session", "Stop _Recording");

        // No tab: Start and Stop stay visible and disabled; Pause and Resume are hidden.
        start.IsVisible.Should().BeTrue();
        start.IsEnabled.Should().BeFalse();
        stop.IsVisible.Should().BeTrue();
        stop.IsEnabled.Should().BeFalse();
        pause.IsVisible.Should().BeFalse();
        resume.IsVisible.Should().BeFalse();

        var tab = OpenTab();
        Dispatcher.UIThread.RunJobs();
        start.IsEnabled.Should().BeTrue();
        stop.IsEnabled.Should().BeFalse();

        _host.StartRecording(tab);
        Dispatcher.UIThread.RunJobs();
        start.IsVisible.Should().BeTrue("menus keep Start visible unlike the toolbar");
        pause.IsVisible.Should().BeTrue();
        resume.IsVisible.Should().BeFalse();
        stop.IsVisible.Should().BeTrue();
        stop.IsEnabled.Should().BeTrue();

        tab.PauseRecording();
        Dispatcher.UIThread.RunJobs();
        pause.IsVisible.Should().BeFalse();
        resume.IsVisible.Should().BeTrue();
        stop.IsEnabled.Should().BeTrue();

        tab.StopRecording();
        Dispatcher.UIThread.RunJobs();
        pause.IsVisible.Should().BeFalse();
        resume.IsVisible.Should().BeFalse();
        stop.IsVisible.Should().BeTrue();
        stop.IsEnabled.Should().BeFalse();
    }

    [AvaloniaFact]
    public void BitwardenLoginAndCopyOnSelect_FollowActionState_AndMirrorToMacNativeMenu()
    {
        var menu = BuildDefault(fillSlot: (slotId, item) =>
        {
            if (slotId == MenuBarLayout.ThemeSlot)
                item.Items.Add(new MenuItem { Header = "PolyTerm" });
        });
        var native = NativeMenuMirror.Build(
            menu,
            exclude: item => MenuBarBuilder.GetActionId(item) is "action.app.exit" or "action.help.about",
            mapGesture: NativeMenuMirror.ToMacGesture);

        var viewMenu = native.Items.OfType<NativeMenuItem>().Single(i => i.Header == "View").Menu!;
        var nativeBitwarden = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Bitwarden Login…");
        var nativeCopy = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Copy on Select");

        var bitwarden = FindItem(menu, "_View", "_Bitwarden Login…");
        var copy = FindItem(menu, "_View", "C_opy on Select");

        bitwarden.IsVisible.Should().BeFalse();
        nativeBitwarden.IsVisible.Should().BeFalse();

        _registry.SetBitwardenLoginAvailable(true);
        Dispatcher.UIThread.RunJobs();
        bitwarden.IsVisible.Should().BeTrue();
        nativeBitwarden.IsVisible.Should().BeTrue();

        copy.ToggleType.Should().Be(MenuItemToggleType.CheckBox);
        nativeCopy.ToggleType.Should().Be(MenuItemToggleType.CheckBox);
        copy.IsChecked.Should().BeFalse();
        nativeCopy.IsChecked.Should().BeFalse();

        _registry.SetCopyOnSelect(true);
        Dispatcher.UIThread.RunJobs();
        copy.IsChecked.Should().BeTrue();
        nativeCopy.IsChecked.Should().BeTrue();

        ((INativeMenuItemExporterEventsImplBridge)nativeCopy).RaiseClicked();
        _host.Ran.Should().Equal("ToggleCopyOnSelect");
    }

    [AvaloniaFact]
    public void Shortcuts_ComeFromActions_AndMacNativeMenuExcludesExitAndAbout()
    {
        var menu = BuildDefault(fillSlot: (slotId, item) =>
        {
            if (slotId == MenuBarLayout.ThemeSlot)
                item.Items.Add(new MenuItem { Header = "PolyTerm" });
        });

        var quick = FindItem(menu, "_File", "_Quick Connect…");
        var palette = FindItem(menu, "_View", "_Command Palette…");
        quick.InputGesture.Should().Be(KeyGesture.Parse("Ctrl+Shift+K"));
        palette.InputGesture.Should().Be(KeyGesture.Parse("Ctrl+Shift+P"));

        var native = NativeMenuMirror.Build(
            menu,
            exclude: item => MenuBarBuilder.GetActionId(item) is "action.app.exit" or "action.help.about",
            mapGesture: NativeMenuMirror.ToMacGesture);

        var fileItems = native.Items.OfType<NativeMenuItem>().Single(i => i.Header == "File").Menu!.Items;
        fileItems.OfType<NativeMenuItem>().Select(i => i.Header).Should().NotContain("Exit");
        fileItems[^1].Should().NotBeOfType<NativeMenuItemSeparator>("trailing separator before excluded Exit is dropped");
        fileItems.OfType<NativeMenuItem>().Single(i => i.Header == "Quick Connect…").Gesture
            .Should().Be(new KeyGesture(Key.K, KeyModifiers.Meta | KeyModifiers.Shift));

        var viewItems = native.Items.OfType<NativeMenuItem>().Single(i => i.Header == "View").Menu!.Items;
        viewItems.OfType<NativeMenuItem>().Single(i => i.Header == "Command Palette…").Gesture
            .Should().Be(new KeyGesture(Key.P, KeyModifiers.Meta | KeyModifiers.Shift));

        var helpItems = native.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Help").Menu!.Items;
        helpItems.Should().ContainSingle().Which.Should().BeOfType<NativeMenuItem>()
            .Which.Header.Should().Be("Open Log Folder");
    }

    [AvaloniaFact]
    public void UnknownActionIds_AreSkipped_AndOrphanedSeparatorsAreDropped()
    {
        IReadOnlyList<MenuSubmenuEntry> layout =
        [
            new("_Test",
            [
                MenuSeparatorEntry.Instance,
                new MenuActionEntry("action.fromFuture.unknown"),
                MenuSeparatorEntry.Instance,
                new MenuActionEntry("action.macros.manage"),
                MenuSeparatorEntry.Instance,
                MenuSeparatorEntry.Instance,
                new MenuActionEntry("action.app.exit"),
                MenuSeparatorEntry.Instance,
            ]),
            new("_Empty",
            [
                new MenuActionEntry("action.fromFuture.onlyItem"),
            ]),
        ];

        var menu = new Menu();
        MenuBarBuilder.Populate(menu, _registry, layout);

        Describe(menu.Items).Should().Equal("_Test");
        Describe(TopMenu(menu, "_Test").Items).Should().Equal("_Manage Macros…", "---", "E_xit");
    }

    [AvaloniaFact]
    public void Header_FollowsActionMenuText_WhenNoOverrideIsGiven()
    {
        var menu = new Menu();
        MenuBarBuilder.Populate(menu, _registry,
        [
            new("_Dynamic", [new MenuActionEntry("action.recording.toggle")]),
        ]);

        var item = TopMenu(menu, "_Dynamic").Items.OfType<MenuItem>().Single();
        item.Header.Should().Be("Record");

        var tab = OpenTab();
        _host.StartRecording(tab);
        Dispatcher.UIThread.RunJobs();

        item.Header.Should().Be("Pause");
    }
}
