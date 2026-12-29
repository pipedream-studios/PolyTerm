using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.CommandPalette;
using PolyTerm.App.Icons;
using PolyTerm.App.Macros;
using PolyTerm.App.Serial;
using PolyTerm.App.Themes;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Issue #660: checks every list, combo box, tree and tab strip that binds objects through a template so no
/// container's accessible name falls back to a CLR class name or raw record dump.
/// </summary>
public sealed class ListAccessibleNameTests
{
    private static List<string> ListBoxItemNames(Visual root) =>
        root.GetVisualDescendants()
            .OfType<ListBoxItem>()
            .Select(item =>
            {
                var peerName = ControlAutomationPeer.CreatePeerForElement(item).GetName();
                AutomationProperties.GetName(item).Should().Be(peerName, "the list container should bind AutomationProperties.Name explicitly");
                return peerName;
            })
            .ToList();

    private static void AssertNoTypeNameLeaks(IEnumerable<string?> names)
    {
        foreach (var name in names)
        {
            name.Should().NotBeNullOrWhiteSpace();
            name!.Should().NotContain("PolyTerm.");
            name.Should().NotContain(" { ");
        }
    }

    [AvaloniaFact]
    public void MacrosWindow_RowsUseMacroName()
    {
        ThemeTestHost.FluentApp();
        var vm = new MacrosViewModel(
        [
            new MacroDefinition { Name = "show-uptime", Body = "uptime" },
            new MacroDefinition { Name = "tail-logs", Body = "journalctl -f" },
        ], _ => { });

        var window = new MacrosWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(window);
            names.Should().Equal("show-uptime", "tail-logs");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void TunnelsWindow_RowsDescribeNameSummaryAndDisabledState()
    {
        ThemeTestHost.FluentApp();
        var vm = new TunnelsViewModel(
        [
            new TunnelDefinition
            {
                Kind = TunnelKind.Local,
                Name = "Database",
                BindAddress = "127.0.0.1",
                BindPort = 5432,
                DestinationHost = "db.internal",
                DestinationPort = 5432,
                AutoStart = true,
            },
            new TunnelDefinition
            {
                Kind = TunnelKind.Dynamic,
                BindAddress = "127.0.0.1",
                BindPort = 1080,
                AutoStart = false,
            },
        ]);

        var window = new TunnelsWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(window);
            names.Should().Equal(
                "Database, Local  127.0.0.1:5432 → db.internal:5432",
                "Dynamic (SOCKS)  127.0.0.1:1080, disabled");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void TunnelDefinition_SetTunnels_DoesNotSerializeComputedProperties()
    {
        var tunnel = new TunnelDefinition
        {
            Kind = TunnelKind.Dynamic,
            Name = "socks",
            BindAddress = "127.0.0.1",
            BindPort = 1080,
            AutoStart = false,
        };
        var settings = new Dictionary<string, JsonElement>();

        settings.SetTunnels([tunnel]);

        var json = settings["tunnels"].GetRawText();
        json.Should().NotContain(nameof(TunnelDefinition.AccessibleName));
        json.Should().NotContain(nameof(TunnelDefinition.Summary));

        var loaded = settings.GetTunnels();
        loaded.Should().ContainSingle();
        loaded[0].Name.Should().Be("socks");
        loaded[0].Kind.Should().Be(TunnelKind.Dynamic);
        loaded[0].BindPort.Should().Be(1080);
        loaded[0].AutoStart.Should().BeFalse();
    }

    [AvaloniaFact]
    public void DetachedSessionsDialog_RowsUseDisplayName()
    {
        ThemeTestHost.FluentApp();
        var window = new DetachedSessionsDialog(
        [
            new DetachedSessionItem(Guid.NewGuid(), "prod-web-01"),
            new DetachedSessionItem(Guid.NewGuid(), "staging-db"),
        ]);

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(window);
            names.Should().Equal("prod-web-01", "staging-db");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void CommandPaletteWindow_RowsDescribeCategoryTitleAndShortcut()
    {
        ThemeTestHost.FluentApp();
        var vm = new CommandPaletteViewModel(
        [
            new PaletteCommand("New Connection", "Connections", "Ctrl+N", () => { }),
            new PaletteCommand("Toggle Sidebar", "View", null, () => { }),
        ]);

        var window = new CommandPaletteWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(window);
            names.Should().Equal(
                "Connections: New Connection, Ctrl+N",
                "View: Toggle Sidebar");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SftpBrowserView_RowsDescribeEntryKindSizeAndTimestamp()
    {
        ThemeTestHost.FluentApp();
        var modified = new DateTimeOffset(2026, 12, 20, 10, 30, 0, TimeSpan.Zero);
        var modifiedText = modified.LocalDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        var channel = new Mock<IFileTransferChannel>();
        channel.Setup(c => c.ListAsync("/", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new RemoteFileInfo { Name = "etc", FullPath = "/etc", IsDirectory = true, Size = 0, LastModified = modified, Permissions = "rwxr-xr-x" },
                new RemoteFileInfo { Name = "notes.txt", FullPath = "/notes.txt", IsDirectory = false, Size = 2048, LastModified = modified, Permissions = "rw-r--r--" },
            ]);

        using var vm = new SftpBrowserViewModel(channel.Object);
        await vm.NavigateCommand.ExecuteAsync("/");

        var view = new SftpBrowserView { DataContext = vm };
        var window = new Window { Width = 600, Height = 400, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(view);
            names.Should().Equal(
                $"etc, folder, {modifiedText}",
                $"notes.txt, 2.0 KB, {modifiedText}");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ToolbarParameterPickerWindow_RowsDescribeLabelDetailAndDisabledReason()
    {
        ThemeTestHost.FluentApp();
        var window = new ToolbarParameterPickerWindow(
            "Choose a connection",
            "No connections.",
            [
                new ActionParameterChoice("id-1", "prod-server", "Connect to prod-server", Detail: "ssh://prod:22"),
                new ActionParameterChoice("id-2", "win-box", "Connect to win-box", IsEnabled: false, DisabledToolTip: "RDP isn't available here."),
            ]);

        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var names = ListBoxItemNames(window);
            names.Should().Equal(
                "prod-server, ssh://prod:22",
                "win-box, Unavailable: RDP isn't available here.");
            AssertNoTypeNameLeaks(names);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void ManageThemesWindow_InstalledAndBrowseRowsHaveAccessibleNames_AndUpdateLive()
    {
        var app = ThemeTestHost.FluentApp();
        var logger = new ListLogger();
        var baseColors = ThemeBase.FromApplication(app);
        var root = Path.Combine(Path.GetTempPath(), "polyterm-a11y-themes-" + Guid.NewGuid().ToString("N"));
        var installed = new InstalledThemes(Path.Combine(root, "themes"), baseColors, logger);
        var manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, logger), () => true);

        var repo = new FakeThemeRepository()
            .Add("sample", ThemeTestHost.Theme(dark: """ "colors": { "Fluent.ChromeBackground": "#202040" } """, id: "sample"));
        var window = new ManageThemesWindow(manager, installed, id => manager.Apply(id, manager.Appearance))
        {
            GetIndex = repo.GetIndex,
            GetZip = repo.GetZip,
        };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var themeList = window.FindControl<ListBox>("ThemeList")!;
            var installedItems = themeList.GetVisualDescendants().OfType<ListBoxItem>().ToList();
            installedItems.Should().NotBeEmpty();

            var installedNames = installedItems.Select(i => ControlAutomationPeer.CreatePeerForElement(i).GetName()).ToList();
            AssertNoTypeNameLeaks(installedNames);
            installedNames[0].Should().Contain("In use");

            // Check live update when InUse changes on ThemeRow.
            var firstRow = (ThemeRow)installedItems[0].DataContext!;
            firstRow.InUse = false;
            Dispatcher.UIThread.RunJobs();
            ControlAutomationPeer.CreatePeerForElement(installedItems[0]).GetName().Should().NotContain("In use");

            // Check BrowseRow container and live updates in BrowseList too.
            window.FindControl<TabControl>("Tabs")!.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var browseList = window.FindControl<ListBox>("BrowseList")!;
            var browseItem = browseList.GetVisualDescendants().OfType<ListBoxItem>().Single();
            var browseRow = (BrowseRow)browseItem.DataContext!;
            ControlAutomationPeer.CreatePeerForElement(browseItem).GetName().Should().Be("sample, Dark");

            browseRow.CanUpdate = true;
            Dispatcher.UIThread.RunJobs();
            ControlAutomationPeer.CreatePeerForElement(browseItem).GetName().Should().Be("sample, Dark, Update available");

            browseRow.CanUpdate = false;
            browseRow.InUse = true;
            Dispatcher.UIThread.RunJobs();
            ControlAutomationPeer.CreatePeerForElement(browseItem).GetName().Should().Be("sample, Dark, In use");
            AssertNoTypeNameLeaks([ControlAutomationPeer.CreatePeerForElement(browseItem).GetName()]);

            // Verify nested preview ItemsControls don't leak VariantPreview or Brush class names.
            var allPeerNames = window.GetVisualDescendants()
                .OfType<Control>()
                .Select(c => ControlAutomationPeer.CreatePeerForElement(c).GetName())
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            allPeerNames.Should().OnlyContain(n =>
                !n!.Contains("VariantPreview", StringComparison.Ordinal)
                && !n.Contains("SolidColorBrush", StringComparison.Ordinal)
                && !n.Contains("PolyTerm.", StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
            manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
            IconLibrary.Use(null);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task NewConnectionAndEditFolderComboBoxes_HaveReadableNames_NotRecordDumps()
    {
        ThemeTestHost.FluentApp();
        var folder = new ConnectionProfile { Name = "Production", IsFolder = true };
        var jump = new ConnectionProfile { Name = "bastion", ProtocolId = "ssh", Host = "bastion.example", Port = 22 };

        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([folder, jump]);
        store.Setup(s => s.ResolveAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => id == folder.Id ? folder : jump);

        var ssh = new Mock<IProtocolDescriptor>();
        ssh.Setup(d => d.Id).Returns("ssh");
        ssh.Setup(d => d.DisplayName).Returns("SSH");
        ssh.Setup(d => d.DefaultPort).Returns(22);
        string? sshReason = null;
        ssh.Setup(d => d.IsAvailable(out sshReason)).Returns(true);

        var rdp = new Mock<IProtocolDescriptor>();
        rdp.Setup(d => d.Id).Returns("rdp");
        rdp.Setup(d => d.DisplayName).Returns("RDP");
        rdp.Setup(d => d.DefaultPort).Returns(3389);
        string? rdpReason = "FreeRDP shim not found.";
        rdp.Setup(d => d.IsAvailable(out rdpReason)).Returns(false);

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.All).Returns([ssh.Object, rdp.Object]);
        registry.Setup(r => r.Find("ssh")).Returns(ssh.Object);
        registry.Setup(r => r.Find("rdp")).Returns(rdp.Object);

        var sessions = new Mock<ISessionManager>();
        var ports = new Mock<IComPortWatcher>();
        ports.Setup(p => p.CurrentPorts).Returns([]);

        var tree = new ConnectionTreeViewModel(store.Object, sessions.Object, registry.Object, ports.Object);
        var vm = new NewConnectionViewModel(store.Object, tree, registry.Object, existing: null);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await Dispatcher.UIThread.InvokeAsync(() => { });

        var window = new NewConnectionWindow { DataContext = vm };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Check ProtocolComboBox value and dropdown items.
            var protocolCombo = window.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetAutomationId(c) == "ProtocolComboBox");
            var protocolPeer = ControlAutomationPeer.CreatePeerForElement(protocolCombo);
            protocolPeer.GetProvider<IValueProvider>()?.Value.Should().Be("SSH");

            protocolCombo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var protocolItems = Enumerable.Range(0, vm.Protocols.Count)
                .Select(i => protocolCombo.ContainerFromIndex(i))
                .OfType<ComboBoxItem>()
                .ToList();
            protocolItems.Should().HaveCount(2);
            protocolItems.Select(i => ControlAutomationPeer.CreatePeerForElement(i).GetName())
                .Should().Equal("RDP, Unavailable: FreeRDP shim not found.", "SSH");
            protocolCombo.IsDropDownOpen = false;

            // Check every templated ComboBox item type formats cleanly (also backs ComboBox IValueProvider).
            vm.Protocols.Select(p => p.ToString()).Should().Equal("RDP, Unavailable: FreeRDP shim not found.", "SSH");
            vm.FlowControlOptions.Select(f => f.ToString()).Should().NotBeEmpty().And.OnlyContain(s => !s.Contains("FlowControlItem"));
            vm.KeyboardModeOptions.Select(k => k.ToString()).Should().NotBeEmpty().And.OnlyContain(s => !s.Contains("KeyboardModeItem"));
            vm.KeyboardLayoutOptions.Select(k => k.ToString()).Should().NotBeEmpty().And.OnlyContain(s => !s.Contains("KeyboardLayoutItem"));
            vm.Folders.Select(f => f.ToString()).Should().Contain("Production").And.OnlyContain(s => !s.Contains("FolderItem"));
            vm.JumpHosts.Select(j => j.ToString()).Should().Contain("bastion").And.OnlyContain(s => !s.Contains("JumpHostItem"));

            // Check RdpDriveSharesList doesn't expose RdpDriveShareItem as any peer name.
            vm.SelectedProtocol = vm.Protocols.Single(p => p.Id == "rdp");
            vm.SelectAdvancedTabCommand.Execute(null);
            vm.RdpDriveShares.Add(new RdpDriveShareItem("Home", "/home/user", _ => { }));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var sharesList = window.GetVisualDescendants().OfType<ItemsControl>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetAutomationId(c) == "RdpDriveSharesList");
            var sharePeerNames = sharesList.GetVisualDescendants()
                .OfType<Control>()
                .Select(c => ControlAutomationPeer.CreatePeerForElement(c).GetName())
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList();
            sharePeerNames.Should().OnlyContain(n => !n!.Contains("RdpDriveShareItem", StringComparison.Ordinal));
        }
        finally
        {
            window.Close();
        }

        // Also check EditFolderWindow's parent ComboBox.
        var editVm = new EditFolderViewModel(store.Object, folder, tree, credentialProviders: []);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        var editWindow = new EditFolderWindow { DataContext = editVm };
        editWindow.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            editWindow.UpdateLayout();

            var parentCombo = editWindow.GetVisualDescendants().OfType<ComboBox>()
                .Single(c => Avalonia.Automation.AutomationProperties.GetAutomationId(c) == "FolderParentComboBox");
            var parentValue = ControlAutomationPeer.CreatePeerForElement(parentCombo).GetProvider<IValueProvider>()?.Value;
            parentValue.Should().NotBeNullOrWhiteSpace();
            parentValue!.Should().NotContain("FolderItem");
        }
        finally
        {
            editWindow.Close();
        }
    }

    [AvaloniaFact]
    public void ConnectionTreeAndSessionTabs_ContainersExposeReadableNames_AndTabsUpdateLive()
    {
        ThemeTestHost.FluentApp();

        // Build a ConnectionNodeViewModel trio: a folder, an available SSH node, and an unavailable RDP node.
        var ssh = new Mock<IProtocolDescriptor>();
        ssh.Setup(d => d.Id).Returns("ssh");
        ssh.Setup(d => d.DisplayName).Returns("SSH");
        string? sshReason = null;
        ssh.Setup(d => d.IsAvailable(out sshReason)).Returns(true);

        var rdp = new Mock<IProtocolDescriptor>();
        rdp.Setup(d => d.Id).Returns("rdp");
        rdp.Setup(d => d.DisplayName).Returns("RDP");
        string? rdpReason = "FreeRDP shim missing.";
        rdp.Setup(d => d.IsAvailable(out rdpReason)).Returns(false);

        var registry = new Mock<IProtocolRegistry>();
        registry.Setup(r => r.Find("ssh")).Returns(ssh.Object);
        registry.Setup(r => r.Find("rdp")).Returns(rdp.Object);

        var ports = new Mock<IComPortWatcher>();
        ports.Setup(p => p.CurrentPorts).Returns([]);

        var treeVm = new ConnectionTreeViewModel(new Mock<IProfileStore>().Object, new Mock<ISessionManager>().Object, registry.Object, ports.Object);
        var folderNode = new ConnectionNodeViewModel(
            new ConnectionProfile { Name = "Production", IsFolder = true }, treeVm);
        var sshNode = new ConnectionNodeViewModel(
            new ConnectionProfile { Name = "web-01", ProtocolId = "ssh" }, treeVm);
        var rdpNode = new ConnectionNodeViewModel(
            new ConnectionProfile { Name = "win-01", ProtocolId = "rdp" }, treeVm);

        var session = new Mock<IProtocolSession>();
        session.Setup(s => s.SessionId).Returns(Guid.NewGuid());
        session.Setup(s => s.State).Returns(SessionState.Connected);
        session.Setup(s => s.Profile).Returns(new ConnectionProfile { Name = "web-01", ProtocolId = "ssh" });
        using var tabVm = new SessionTabViewModel(session.Object);

        // Load the real MainWindow so this exercises MainWindow.axaml's own TreeView and TabControl styles.
        var window = new MainWindow();
        window.Show();
        try
        {
            var treeView = window.GetVisualDescendants().OfType<TreeView>().Single();
            var tabControl = window.GetVisualDescendants().OfType<TabControl>()
                .Single(c => AutomationProperties.GetAutomationId(c) == "SessionTabControl");

            treeView.ItemsSource = new[] { folderNode, sshNode, rdpNode };
            tabControl.ItemsSource = new[] { tabVm };
            tabControl.SelectedItem = tabVm;

            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var treeItems = treeView.GetVisualDescendants().OfType<TreeViewItem>().ToList();
            treeItems.Should().HaveCount(3);
            treeItems.Select(AutomationProperties.GetName)
                .Should().Equal("Production", "web-01", "win-01, Unavailable: FreeRDP shim missing.");
            var treeNames = treeItems.Select(t => ControlAutomationPeer.CreatePeerForElement(t).GetName()).ToList();
            treeNames.Should().Equal("Production", "web-01", "win-01, Unavailable: FreeRDP shim missing.");
            AssertNoTypeNameLeaks(treeNames);

            var tabItem = tabControl.GetVisualDescendants().OfType<TabItem>().Single();
            AutomationProperties.GetName(tabItem).Should().Be(tabVm.Title);
            ControlAutomationPeer.CreatePeerForElement(tabItem).GetName().Should().Be(tabVm.Title);

            tabVm.CustomTitle = "Deploy box";
            tabVm.IsRecording = true;
            Dispatcher.UIThread.RunJobs();
            AutomationProperties.GetName(tabItem).Should().Be("Deploy box, recording");
            ControlAutomationPeer.CreatePeerForElement(tabItem).GetName().Should().Be("Deploy box, recording");

            tabVm.IsRecordingPaused = true;
            Dispatcher.UIThread.RunJobs();
            AutomationProperties.GetName(tabItem).Should().Be("Deploy box, recording paused");
            ControlAutomationPeer.CreatePeerForElement(tabItem).GetName().Should().Be("Deploy box, recording paused");

            tabVm.LastErrorMessage = "Connection reset";
            Dispatcher.UIThread.RunJobs();
            AutomationProperties.GetName(tabItem).Should().Be("Deploy box, recording paused, Connection reset");
            ControlAutomationPeer.CreatePeerForElement(tabItem).GetName().Should().Be("Deploy box, recording paused, Connection reset");
        }
        finally
        {
            window.Close();
        }
    }
}
