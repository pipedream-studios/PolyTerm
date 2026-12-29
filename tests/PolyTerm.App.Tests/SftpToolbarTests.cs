using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers the SFTP browser's toolbar on the action registry and saved layouts (issue #457): the <c>action.sftp.*</c>
/// actions following the active tab's browser, the panel drawing a layout, and editing it by dragging (issue #475).
/// </summary>
public sealed class SftpToolbarTests : IDisposable
{
    private static readonly string[] Everything =
    [
        "action.sftp.up", "action.sftp.refresh", "action.sftp.newFolder", "action.sftp.edit", "action.sftp.rename",
        "action.sftp.permissions", "action.sftp.delete", "action.sftp.download", "action.sftp.upload",
    ];

    private readonly ActionTestHost _host = new();
    private readonly MainViewModel _viewModel = ActionTestHost.MakeViewModel();
    private readonly ActionRegistry _registry;
    private readonly List<SessionTabViewModel> _tabs = [];
    private readonly Mock<IFileTransferChannel> _channel = new();

    public SftpToolbarTests()
    {
        _registry = new ActionRegistry(_viewModel, _host.Handlers);
        _channel.SetupGet(c => c.InitialDirectory).Returns("/home/user");
        _channel.Setup(c => c.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new RemoteFileInfo { Name = "docs", FullPath = "/home/user/docs", IsDirectory = true },
            new RemoteFileInfo { Name = "a.txt", FullPath = "/home/user/a.txt", IsDirectory = false },
        });
    }

    public void Dispose()
    {
        foreach (var tab in _tabs) tab.Dispose();
        _host.Dispose();
        IconLibrary.Use(null);
    }

    private UiAction Action(string id) => _registry[id];

    private async Task<SftpBrowserViewModel> OpenBrowser()
    {
        var tab = ActionTestHost.MakeTab(files: _channel.Object);
        _tabs.Add(tab);
        _viewModel.Tabs.Add(tab);
        _viewModel.ActiveTab = tab;
        tab.ToggleSftpPanel();
        await Settle(tab.SftpBrowser!);
        return tab.SftpBrowser!;
    }

    /// <summary>Lets the browser finish listing a directory, which ends back on the UI thread.</summary>
    private static async Task Settle(SftpBrowserViewModel browser)
    {
        for (var i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (!browser.IsBusy) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("The browser never finished listing.");
    }

    private static void Select(SftpBrowserViewModel browser, string name) =>
        browser.SelectedEntry = browser.Entries.Single(e => e.Name == name);

    private IEnumerable<string> Enabled() => Everything.Where(id => Action(id).IsEnabled);

    // ----- the actions -----

    [Fact]
    public void TheSftpActions_AreIdsOfTheirOwn_OnTheSftpToolbar()
    {
        _registry.Actions.Where(a => a.Toolbar == ToolbarLayoutStore.Sftp).Select(a => a.Id)
            .Should().BeEquivalentTo(Everything);
        // The built-in layout has every one of them, and no other.
        ToolbarLayout.DefaultSftp.Where(i => i.StartsWith("action.", StringComparison.Ordinal)).Should().BeEquivalentTo(Everything);
        Action("action.sftp.toggle").Toolbar.Should().Be(ToolbarLayoutStore.Main, "it opens the panel, from the main toolbar");
    }

    [Fact]
    public void WithoutABrowser_NoSftpActionApplies_AndThePaletteLeavesThemOut()
    {
        Enabled().Should().BeEmpty();
        _registry.PaletteCommands().Select(c => c.Category).Should().NotContain("SFTP");
    }

    [AvaloniaFact]
    public async Task TheActions_FollowTheBrowsersState()
    {
        var browser = await OpenBrowser();

        // Nothing is selected yet. The listing ends at /home/user, so there is a parent to go to.
        Enabled().Should().BeEquivalentTo(
            "action.sftp.up", "action.sftp.refresh", "action.sftp.newFolder", "action.sftp.upload");

        Select(browser, "a.txt");
        Enabled().Should().BeEquivalentTo(Everything, "a file can be downloaded and edited, as well as renamed and so on");

        Select(browser, "docs");
        Enabled().Should().BeEquivalentTo(
            "action.sftp.up", "action.sftp.refresh", "action.sftp.newFolder", "action.sftp.upload",
            "action.sftp.rename", "action.sftp.permissions", "action.sftp.delete");

        browser.SelectedEntry = null;
        Action("action.sftp.rename").IsEnabled.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Up_NeedsAParent_AndRefreshAndNewFolderWaitForTheBrowserToBeFree()
    {
        var browser = await OpenBrowser();
        await browser.NavigateFromBarAsync("/");
        await Settle(browser);
        Action("action.sftp.up").IsEnabled.Should().BeFalse("the root has no parent");

        var gate = new TaskCompletionSource<IReadOnlyList<RemoteFileInfo>>();
        _channel.Setup(c => c.ListAsync("/slow", It.IsAny<CancellationToken>())).Returns(gate.Task);
        var navigating = browser.NavigateFromBarAsync("/slow");
        browser.IsBusy.Should().BeTrue();
        Action("action.sftp.refresh").IsEnabled.Should().BeFalse();
        Action("action.sftp.newFolder").IsEnabled.Should().BeFalse();

        gate.SetResult([]);
        await navigating;
        await Settle(browser);
        Action("action.sftp.refresh").IsEnabled.Should().BeTrue();
        Action("action.sftp.newFolder").IsEnabled.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task RunningAnAction_DoesWhatItsButtonDid()
    {
        var browser = await OpenBrowser();

        Action("action.sftp.refresh").Execute();
        await Settle(browser);
        _channel.Verify(c => c.ListAsync("/home/user", It.IsAny<CancellationToken>()), Times.Exactly(2));

        Action("action.sftp.up").Execute();
        await Settle(browser);
        browser.CurrentPath.Should().Be("/home");
    }

    [AvaloniaFact]
    public async Task ActionsThatDoNotApply_DoNothingWhenRun()
    {
        var browser = await OpenBrowser();
        var prompted = false;
        browser.PromptForNameAsync = (_, _) => { prompted = true; return Task.FromResult<string?>(null); };

        Action("action.sftp.rename").Execute(); // nothing is selected

        prompted.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task TheActions_FollowTheActiveTab()
    {
        await OpenBrowser();
        Action("action.sftp.refresh").IsEnabled.Should().BeTrue();

        var other = ActionTestHost.MakeTab();
        _tabs.Add(other);
        _viewModel.Tabs.Add(other);
        _viewModel.ActiveTab = other;

        Enabled().Should().BeEmpty("the other tab has no SFTP browser");
    }

    [AvaloniaFact]
    public async Task ClosingThePanel_TurnsTheActionsOff_AndOpeningItAgainTurnsThemOn()
    {
        await OpenBrowser();
        var tab = _viewModel.ActiveTab!;
        Action("action.sftp.refresh").IsEnabled.Should().BeTrue();

        tab.ToggleSftpPanel(); // closes it; the tab keeps its browser
        tab.SftpBrowser.Should().NotBeNull();
        Enabled().Should().BeEmpty();
        _registry.PaletteCommands().Select(c => c.Category).Should().NotContain("SFTP");
        var listed = _channel.Invocations.Count;
        Action("action.sftp.refresh").Execute();
        _channel.Invocations.Count.Should().Be(listed, "a closed panel has nothing to refresh");

        tab.ToggleSftpPanel();
        Action("action.sftp.refresh").IsEnabled.Should().BeTrue();
        _registry.PaletteCommands().Select(c => c.Category).Should().Contain("SFTP");
    }

    [AvaloniaFact]
    public async Task ThePaletteListsTheSftpActions_WhileABrowserIsThere()
    {
        await OpenBrowser();

        _registry.PaletteCommands().Where(c => c.Category == "SFTP").Select(c => c.Title).Should().Equal(
            "SFTP: Go to Parent Directory", "SFTP: Refresh", "SFTP: New Folder…", "SFTP: Upload Files…");
    }

    // ----- the panel -----

    private (Window Window, SftpBrowserView View) ShowPanel(SftpBrowserViewModel browser, ToolbarOptions? options = null,
        IReadOnlyList<string>? items = null, Action<SftpBrowserView>? customise = null)
    {
        var view = new SftpBrowserView { DataContext = browser };
        var window = new Window { Width = 1600, Height = 400 };
        // The test app has no control theme, and without one an ItemsControl builds nothing. It comes first,
        // so that the view is styled with it when it joins the window.
        window.Styles.Add(new FluentTheme());
        SftpBrowserView.SetToolbar(window, Context(items, options, customise));
        window.Content = view;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, view);
    }

    private ToolbarContext Context(IReadOnlyList<string>? items, ToolbarOptions? options, Action<SftpBrowserView>? customise = null) =>
        new(ToolbarLayout.Build(_registry, items ?? ToolbarLayout.DefaultSftp), options ?? ToolbarOptions.Default,
            customise ?? (_ => { }), () => { }, CanReset: true);

    private static List<Button> Buttons(SftpBrowserView view, string group) =>
        view.FindControl<ItemsControl>(group)!.GetVisualDescendants().OfType<Button>().ToList();

    private static string Name(Button button) => AutomationProperties.GetName(button)!;

    private static (bool Icon, bool Text) Shown(Button button)
    {
        var content = (StackPanel)button.Content!;
        return (content.Children.OfType<IconPresenter>().Single().IsVisible, content.Children.OfType<TextBlock>().Single().IsVisible);
    }

    [AvaloniaFact]
    public async Task TheBuiltInLayout_HasTheButtonsItAlwaysHad_InTheSameOrderAndLook()
    {
        var (window, view) = ShowPanel(await OpenBrowser());

        Buttons(view, "LeftItems").Select(Name).Should().Equal("Up", "Refresh");
        Buttons(view, "RightItems").Select(Name).Should().Equal(
            "Edit…", "Rename…", "Permissions…", "Delete", "+ Folder", "Download", "Upload");

        var look = Buttons(view, "LeftItems").Concat(Buttons(view, "RightItems")).ToDictionary(Name, Shown);
        look["Up"].Should().Be((true, false), "an icon");
        look["Refresh"].Should().Be((true, false));
        look["Download"].Should().Be((true, true), "an icon and text");
        look["Upload"].Should().Be((true, true));
        foreach (var name in new[] { "Edit…", "Rename…", "Permissions…", "Delete", "+ Folder" })
            look[name].Should().Be((false, true), $"{name} is text");

        // The path box sits between the two groups, in the room they leave.
        var path = view.FindControl<TextBox>("PathBox")!;
        path.Text.Should().Be("/home/user");
        var (left, right) = (view.FindControl<ItemsControl>("LeftItems")!, view.FindControl<ItemsControl>("RightItems")!);
        left.Bounds.Right.Should().BeLessThanOrEqualTo(path.Bounds.Left);
        right.Bounds.Left.Should().BeGreaterThanOrEqualTo(path.Bounds.Right);
        path.Bounds.Width.Should().BeGreaterThan(100);
        window.Close();
    }

    [AvaloniaFact]
    public async Task TheButtons_KeepTheirAutomationIds_AndFollowTheActionsState()
    {
        var browser = await OpenBrowser();
        var (window, view) = ShowPanel(browser);
        var all = Buttons(view, "LeftItems").Concat(Buttons(view, "RightItems")).ToDictionary(Name);

        AutomationProperties.GetAutomationId(all["Refresh"]).Should().Be("SftpRefreshButton");
        AutomationProperties.GetAutomationId(all["Permissions…"]).Should().Be("SftpChmodSelectedButton");
        all["Rename…"].IsEnabled.Should().BeFalse();
        all["Upload"].IsEnabled.Should().BeTrue();

        Select(browser, "a.txt");
        Dispatcher.UIThread.RunJobs();
        all["Rename…"].IsEnabled.Should().BeTrue();
        all["Download"].IsEnabled.Should().BeTrue();
        window.Close();
    }

    [AvaloniaFact]
    public async Task AButton_RunsItsAction()
    {
        var browser = await OpenBrowser();
        var (window, view) = ShowPanel(browser);

        Buttons(view, "LeftItems").Single(b => Name(b) == "Refresh").Command!.Execute(null);
        await Settle(browser);

        _channel.Verify(c => c.ListAsync("/home/user", It.IsAny<CancellationToken>()), Times.Exactly(2));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ASavedLayout_ChoosesTheButtons_AndWhereThePathBoxSits()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), items:
            ["action.sftp.refresh", ToolbarLayout.Separator, "action.sftp.upload", ToolbarLayout.Spacer, "action.sftp.delete"]);

        Buttons(view, "LeftItems").Select(Name).Should().Equal("Refresh", "Upload");
        Buttons(view, "RightItems").Select(Name).Should().Equal("Delete");
        window.Close();
    }

    [AvaloniaFact]
    public async Task APanelInATabsContent_TakesTheWindowsToolbar_AsInTheMainWindow()
    {
        await OpenBrowser();
        var window = new Window { Width = 1600, Height = 400 };
        window.Styles.Add(new FluentTheme());
        SftpBrowserView.SetToolbar(window, Context(["action.sftp.refresh", "action.sftp.upload"], null));
        // The main window shows each tab's panel from the tab control's content template.
        window.Content = new TabControl
        {
            ItemsSource = new[] { _viewModel.ActiveTab! },
            ContentTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<SessionTabViewModel>(
                (tab, _) => new SftpBrowserView { DataContext = tab.SftpBrowser }),
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var view = window.GetVisualDescendants().OfType<SftpBrowserView>().Single();
        Buttons(view, "LeftItems").Select(Name).Should().Equal("Refresh", "Upload");
        window.Close();
    }

    [AvaloniaFact]
    public async Task WithNoSpacer_EveryButtonIsOnTheLeft_AndThereIsNoPathBox()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), items: ["action.sftp.up", "action.sftp.refresh"]);

        Buttons(view, "LeftItems").Select(Name).Should().Equal("Up", "Refresh");
        Buttons(view, "RightItems").Should().BeEmpty();
        view.FindControl<TextBox>("PathBox")!.IsVisible.Should().BeFalse("on this toolbar the spacer is the path box");

        SftpBrowserView.SetToolbar(window, Context(["action.sftp.up", ToolbarLayout.Spacer], null));
        Dispatcher.UIThread.RunJobs();

        view.FindControl<TextBox>("PathBox")!.IsVisible.Should().BeTrue("putting the spacer back puts the path box back");
        window.Close();
    }

    [AvaloniaFact]
    public async Task EndEdit_LeavesThePathBoxOff_IfTheLayoutHasNone()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), items: ["action.sftp.up"]);

        view.BeginEdit(Editor(["action.sftp.up"]));
        view.EndEdit();

        view.FindControl<TextBox>("PathBox")!.IsVisible.Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public async Task AnItemThisBuildDoesNotKnow_IsLeftOut_WithoutBreakingTheRest()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), items: ["action.sftp.up", "action.sftp.future", "action.sftp.upload"]);

        Buttons(view, "LeftItems").Select(Name).Should().Equal("Up", "Upload");
        window.Close();
    }

    [AvaloniaFact]
    public async Task HidingLabels_LeavesTheIconOnEveryButton()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), new ToolbarOptions(ShowLabels: false));

        foreach (var button in Buttons(view, "LeftItems").Concat(Buttons(view, "RightItems")))
            Shown(button).Should().Be((true, false), Name(button));
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(ToolbarIconSize.Small, 13)]
    [InlineData(ToolbarIconSize.Normal, 16)]
    [InlineData(ToolbarIconSize.Large, 22)]
    public async Task TheIconSize_IsTheOptions(ToolbarIconSize size, int expected)
    {
        var (window, view) = ShowPanel(await OpenBrowser(), new ToolbarOptions(IconSize: size));

        var icon = ((StackPanel)Buttons(view, "LeftItems").First().Content!).Children.OfType<IconPresenter>().Single();
        icon.Size.Should().Be(expected);
        window.Close();
    }

    [AvaloniaFact]
    public async Task NormalSpacing_IsTheRoomTheButtonsHaveAlwaysHad()
    {
        var (window, view) = ShowPanel(await OpenBrowser(), items: ["action.sftp.up", "separator", "action.sftp.refresh", "spacer", "action.sftp.upload"]);

        var left = Buttons(view, "LeftItems")[0];
        left.Padding.Should().Be(new Thickness(6, 3));
        left.MinWidth.Should().Be(30);
        left.Margin.Should().Be(new Thickness(0, 0, 2, 0));
        Buttons(view, "RightItems")[0].Margin.Should().Be(new Thickness(2, 0, 0, 0));
        view.GetVisualDescendants().OfType<Border>().First(b => b.Width == 1).Margin.Should().Be(new Thickness(4, 3));
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData(ToolbarSpacing.Compact, 3, 24, 1, 2)]
    [InlineData(ToolbarSpacing.Roomy, 10, 36, 4, 6)]
    public async Task TheSpacing_ChangesTheSidesAndTheGaps_ButNotTheHeight(ToolbarSpacing spacing, double side, double minWidth, double gap, double separatorGap)
    {
        var (window, view) = ShowPanel(await OpenBrowser(), new ToolbarOptions(Spacing: spacing),
            ["action.sftp.up", "separator", "action.sftp.refresh", "spacer", "action.sftp.upload"]);

        var left = Buttons(view, "LeftItems")[0];
        left.Padding.Should().Be(new Thickness(side, 3));
        left.MinWidth.Should().Be(minWidth);
        left.Margin.Should().Be(new Thickness(0, 0, gap, 0));
        left.Bounds.Height.Should().Be(28, "the buttons stay as tall as the path box");
        Buttons(view, "RightItems")[0].Margin.Should().Be(new Thickness(gap, 0, 0, 0));
        view.GetVisualDescendants().OfType<Border>().First(b => b.Width == 1).Margin.Should().Be(new Thickness(separatorGap, 3));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ANewSpacing_ReachesTheButtonsThatAreThere()
    {
        var (window, view) = ShowPanel(await OpenBrowser());
        var normal = Buttons(view, "RightItems")[0].Bounds.Width;

        SftpBrowserView.SetToolbar(window, Context(null, new ToolbarOptions(Spacing: ToolbarSpacing.Roomy)));
        Dispatcher.UIThread.RunJobs();

        Buttons(view, "RightItems")[0].Bounds.Width.Should().BeGreaterThan(normal);
        window.Close();
    }

    [AvaloniaFact]
    public async Task ANewLayout_ReplacesTheButtons_InEveryPanel()
    {
        var (window, view) = ShowPanel(await OpenBrowser());
        Buttons(view, "RightItems").Should().HaveCount(7);

        SftpBrowserView.SetToolbar(window, Context(["action.sftp.up"], null));
        Dispatcher.UIThread.RunJobs();

        Buttons(view, "LeftItems").Select(Name).Should().Equal("Up");
        Buttons(view, "RightItems").Should().BeEmpty();
        window.Close();
    }

    [AvaloniaFact]
    public async Task TheToolbarsRightClickMenu_CustomisesThePanelItWasOpenedOn_AndResets()
    {
        SftpBrowserView? customised = null;
        var (window, view) = ShowPanel(await OpenBrowser(), customise: panel => customised = panel);

        var menu = view.FindControl<DockPanel>("Bar")!.ContextMenu!;
        menu.Items.OfType<MenuItem>().Select(m => m.Header).Should().Equal("Customise toolbar…", "Reset to default");
        menu.Items.OfType<MenuItem>().First().RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        customised.Should().BeSameAs(view);
        window.Close();
    }

    // ----- editing by dragging (issue #475) -----

    private ToolbarEditor Editor(IReadOnlyList<string>? items = null) =>
        new(_registry, items ?? ToolbarLayout.DefaultSftp, ToolbarOptions.Default, ToolbarLayout.DefaultSftp, ToolbarLayoutStore.Sftp);

    private static List<Control> Tiles(Visual root) =>
        root.GetVisualDescendants().OfType<Control>()
            .Where(c => AutomationProperties.GetAutomationId(c)?.StartsWith("ToolbarTile.", StringComparison.Ordinal) == true)
            .ToList();

    [AvaloniaFact]
    public async Task BeginEdit_SwapsTheButtonsAndThePathBox_ForTiles_AndEndEditPutsThemBack()
    {
        var (window, view) = ShowPanel(await OpenBrowser());
        var path = view.FindControl<TextBox>("PathBox")!;

        view.BeginEdit(Editor());
        Dispatcher.UIThread.RunJobs();

        view.IsEditing.Should().BeTrue();
        view.GetVisualDescendants().OfType<Button>().Should().OnlyContain(b => !b.IsEffectivelyVisible, "nothing can run while editing");
        path.IsEffectivelyVisible.Should().BeFalse();
        Tiles(view).Select(t => AutomationProperties.GetAutomationId(t)).Should().Equal(
            ToolbarLayout.DefaultSftp.Select(i => $"ToolbarTile.{i}"));

        view.EndEdit();
        Dispatcher.UIThread.RunJobs();

        view.IsEditing.Should().BeFalse();
        Tiles(view).Should().BeEmpty();
        path.IsEffectivelyVisible.Should().BeTrue();
        Buttons(view, "RightItems").Should().HaveCount(7).And.OnlyContain(b => b.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task WhileEditing_TheStripTakesTheWholeBar_AndOnlyThatPanelIsEdited()
    {
        var browser = await OpenBrowser();
        var (window, view) = ShowPanel(browser);
        var other = new SftpBrowserView { DataContext = browser };
        // A second panel, as another tab would have, with the same toolbar from the window.
        window.Content = null;
        window.Content = new StackPanel { Children = { view, other } };
        Dispatcher.UIThread.RunJobs();

        view.BeginEdit(Editor());
        Dispatcher.UIThread.RunJobs();

        var bar = view.FindControl<DockPanel>("Bar")!;
        var strip = bar.Children.OfType<ToolbarEditStrip>().Single();
        strip.Bounds.Width.Should().BeApproximately(bar.Bounds.Width, 1);
        Tiles(other).Should().BeEmpty();
        Buttons(other, "RightItems").Should().OnlyContain(b => b.IsEffectivelyVisible);
        window.Close();
    }

    [AvaloniaFact]
    public async Task WhileEditing_TheRightClickMenuIsOff()
    {
        var (window, view) = ShowPanel(await OpenBrowser());
        var bar = view.FindControl<DockPanel>("Bar")!;
        var menu = bar.ContextMenu!;
        var items = menu.Items.OfType<MenuItem>().ToList();
        // A right-click runs the panel's own Opening handler first; the popup itself is cancelled after it.
        menu.Opening += (_, e) => e.Cancel = true;
        void RightClick() => bar.RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());

        view.BeginEdit(Editor());
        RightClick();

        items.Should().OnlyContain(m => !m.IsEnabled);

        view.EndEdit();
        RightClick();

        items.Should().OnlyContain(m => m.IsEnabled);
        window.Close();
    }

    [Fact]
    public void TheEditorForTheSftpToolbar_OffersTheSftpActionsOnly()
    {
        var editor = Editor(["action.sftp.up", ToolbarLayout.Spacer]);

        editor.Available.Select(e => e.Id).Should().BeEquivalentTo(Everything.Except(["action.sftp.up"]));
        editor.IsSftp.Should().BeTrue();
        editor.Title.Should().Be("Edit SFTP Toolbar");
        editor.ShowLabelsText.Should().Contain("beside");
        editor.Current.Single(e => e.IsSpacer).Title.Should().Be("Path box", "on this toolbar the spacer is offered as the path box");
        editor.SpacerEntry.Title.Should().Be("Path box");
    }

    [Fact]
    public void TheEditorForTheMainToolbar_OffersNoSftpActionsFromTheBrowser()
    {
        var editor = new ToolbarEditor(_registry, ToolbarLayout.DefaultMain, ToolbarOptions.Default, ToolbarLayout.DefaultMain);

        editor.Available.Select(e => e.Id).Should().NotContain(Everything);
        editor.IsSftp.Should().BeFalse();
        editor.Title.Should().Be("Edit Toolbar");
    }

    [Fact]
    public void TheBuiltInSftpLayout_IsTheDefault_ForTheEditor()
    {
        var editor = new ToolbarEditor(_registry, ToolbarLayout.DefaultSftp, ToolbarOptions.Default, ToolbarLayout.DefaultSftp,
            ToolbarLayoutStore.Sftp);

        editor.IsDefault.Should().BeTrue();
        editor.Available.Should().BeEmpty();
    }

    [Fact]
    public void ASavedSftpLayout_IsKeptAndResetLikeTheMainOne()
    {
        var settings = new AppSettings();
        var store = new ToolbarLayoutStore(settings, () => { });
        store.Get(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp).Should().Equal(ToolbarLayout.DefaultSftp);

        store.Set(ToolbarLayoutStore.Sftp, ["action.sftp.up", "action.sftp.future"], new ToolbarOptions(ShowLabels: false));

        store.Get(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp).Should().Equal("action.sftp.up", "action.sftp.future");
        store.GetOptions(ToolbarLayoutStore.Sftp).ShowLabels.Should().BeFalse();
        store.IsCustomised(ToolbarLayoutStore.Main).Should().BeFalse("the toolbars are saved apart");

        store.Reset(ToolbarLayoutStore.Sftp);
        store.Get(ToolbarLayoutStore.Sftp, ToolbarLayout.DefaultSftp).Should().Equal(ToolbarLayout.DefaultSftp);
    }

    [AvaloniaTheory]
    [InlineData(ToolbarIconSize.Small, true)]
    [InlineData(ToolbarIconSize.Small, false)]
    [InlineData(ToolbarIconSize.Normal, true)]
    [InlineData(ToolbarIconSize.Normal, false)]
    [InlineData(ToolbarIconSize.Large, true)]
    [InlineData(ToolbarIconSize.Large, false)]
    public async Task Buttons_HaveTheSameHeight_AndIconBox_WhenEmojiAndDrawnIconsMix(ToolbarIconSize size, bool showLabels)
    {
        var lucide = IconLibrary.BuiltIn["lucide"];
        IconLibrary.Use(new IconSet("partial", "Partial",
            lucide.Icons.Where(kv => kv.Key != "action.sftp.up").ToDictionary(kv => kv.Key, kv => kv.Value)));

        var (window, view) = ShowPanel(await OpenBrowser(), new ToolbarOptions(ShowLabels: showLabels, IconSize: size));
        var left = Buttons(view, "LeftItems");
        var up = left.Single(b => Name(b) == "Up");
        var refresh = left.Single(b => Name(b) == "Refresh");
        var upIcon = ((StackPanel)up.Content!).Children.OfType<IconPresenter>().Single();
        var refreshIcon = ((StackPanel)refresh.Content!).Children.OfType<IconPresenter>().Single();

        upIcon.Child.Should().BeOfType<TextBlock>("Up falls back to Classic");
        refreshIcon.Child.Should().BeOfType<Viewbox>("Refresh comes from the drawn set");
        up.Bounds.Height.Should().Be(ToolbarDrag.SftpHeight);
        refresh.Bounds.Height.Should().Be(ToolbarDrag.SftpHeight);
        upIcon.Bounds.Size.Should().Be(refreshIcon.Bounds.Size);
        window.Close();
    }

    [AvaloniaFact]
    public void EverySftpAction_HasAnIcon_InBothBuiltInSets()
    {
        foreach (var set in IconLibrary.BuiltIn.Values)
            set.Icons.Keys.Should().Contain(Everything, set.Id);
    }
}
