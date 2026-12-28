using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Tab groups (issue #723): where grouped tabs go, what happens as tabs come and go, and how they look.</summary>
public sealed class TabGroupsTests
{
    private sealed class NoComPorts : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    private sealed class FakeTerminal : ITerminalChannel
    {
#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private static ConnectionProfile Profile(string name, string onClose = "Close") => new()
    {
        Name = name, ProtocolId = "ssh",
        Settings = { ["onClose"] = JsonSerializer.SerializeToElement(onClose) },
    };

    private static IProtocolSession Session(ConnectionProfile profile)
    {
        var id = Guid.NewGuid();
        var terminal = new FakeTerminal();
        return Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile
            && s.State == SessionState.Connected && s.Terminal == terminal);
    }

    private static SessionTabViewModel Tab(string name) => new(Session(Profile(name)));

    /// <summary>A strip with one tab for each word of <paramref name="names"/>, and its groups. No tab is active.</summary>
    private static (ObservableCollection<SessionTabViewModel> Tabs, TabGroups Groups) Strip(string names)
    {
        var tabs = new ObservableCollection<SessionTabViewModel>();
        var groups = new TabGroups(tabs, () => null);
        foreach (var name in names.Split(' ')) groups.Add(Tab(name));
        return (tabs, groups);
    }

    private static string Order(IEnumerable<SessionTabViewModel> tabs) => string.Join(" ", tabs.Select(t => t.Profile.Name));

    private static SessionTabViewModel Named(IEnumerable<SessionTabViewModel> tabs, string name) => tabs.First(t => t.Profile.Name == name);

    /// <summary>Every group's tabs are together, and only the first of each is marked.</summary>
    private static void ShouldBeInOrder(IReadOnlyList<SessionTabViewModel> tabs)
    {
        var runs = tabs.Where((t, i) => t.Group is not null && (i == 0 || tabs[i - 1].Group != t.Group)).ToList();
        runs.Select(t => t.Group).Should().OnlyHaveUniqueItems($"a group's tabs stay together ({Order(tabs)})");
        tabs.Where(t => t.IsFirstInGroup).Should().Equal(runs);
    }

    // ─── Groups ────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void AGroupsName_IsItsIdentity_WhateverItsCase()
    {
        var (_, groups) = Strip("a");

        var prod = groups.GetOrCreate(" Prod ");

        prod.Name.Should().Be("Prod");
        groups.GetOrCreate("PROD").Should().BeSameAs(prod);
        groups.Find("prod").Should().BeSameAs(prod);
        groups.All.Should().Equal(prod);
    }

    [AvaloniaFact]
    public void NewGroups_TakeAColourThatIsNotInUse_WhileThereIsOne()
    {
        var (_, groups) = Strip("a");
        groups.GetOrCreate("chosen", "teal").Color.Should().Be("Teal");
        groups.GetOrCreate("unknown", "Chartreuse").Color.Should().NotBe("Teal").And.BeOneOf(TabColors.All);

        while (groups.All.Count < TabColors.All.Count) groups.GetOrCreate($"g{groups.All.Count}");

        groups.All.Select(g => g.Color).Should().BeEquivalentTo(TabColors.All);
        groups.GetOrCreate("one more").Color.Should().BeOneOf(TabColors.All);
    }

    [AvaloniaFact]
    public void Grouping_PutsATabAfterItsGroupsLastOne_FromEitherSide()
    {
        var (tabs, groups) = Strip("a b c d e");
        var prod = groups.GetOrCreate("prod");

        groups.SetGroup(Named(tabs, "c"), prod);
        Order(tabs).Should().Be("a b c d e", "the first tab in a group stays where it is");
        groups.SetGroup(Named(tabs, "e"), prod);
        Order(tabs).Should().Be("a b c e d");
        groups.SetGroup(Named(tabs, "a"), prod);
        Order(tabs).Should().Be("b c e a d");

        Order(groups.TabsIn(prod)).Should().Be("c e a");
        ShouldBeInOrder(tabs);
    }

    [AvaloniaTheory]
    [InlineData("a", "a b c d")]
    [InlineData("b", "a c b d")]
    [InlineData("c", "a b c d")]
    public void LeavingAGroup_MovesATab_OnlyIfItWouldSplitTheGroup(string leaves, string expected)
    {
        foreach (var toAnotherGroup in new[] { false, true })
        {
            var (tabs, groups) = Strip("a b c d");
            var prod = groups.GetOrCreate("prod");
            foreach (var name in new[] { "a", "b", "c" }) groups.SetGroup(Named(tabs, name), prod);

            groups.SetGroup(Named(tabs, leaves), toAnotherGroup ? groups.GetOrCreate("other") : null);

            Order(tabs).Should().Be(expected);
            ShouldBeInOrder(tabs);
        }
    }

    [AvaloniaFact]
    public void ANewTab_GoesAtTheEnd_OrNextToItsGroup()
    {
        var (tabs, groups) = Strip("a b");
        var prod = groups.GetOrCreate("prod");
        groups.Add(Tab("first"), prod);
        groups.Add(Tab("c"));
        groups.Add(Tab("second"), prod);

        Order(tabs).Should().Be("a b first second c");
        ShouldBeInOrder(tabs);
    }

    [AvaloniaFact]
    public void Renaming_KeepsTheGroup_AndJoinsAnotherOfThatName()
    {
        var (tabs, groups) = Strip("a b c d");
        var prod = groups.GetOrCreate("prod");
        var staging = groups.GetOrCreate("staging");
        groups.SetGroup(tabs[0], prod);
        groups.SetGroup(tabs[1], prod);
        groups.SetGroup(tabs[3], staging);

        groups.Rename(prod, "PROD");
        prod.Name.Should().Be("PROD", "changing only the case is a rename, not a clash with itself");

        groups.Rename(prod, "Staging");

        groups.All.Should().Equal(staging);
        staging.Name.Should().Be("staging");
        Order(tabs).Should().Be("c d a b");
        tabs.Skip(1).Should().OnlyContain(t => t.Group == staging);
        ShouldBeInOrder(tabs);
        groups.Restore(prod).Should().BeSameAs(staging, "a detached session from the old group comes back to the joined one");
    }

    [AvaloniaFact]
    public void Ungrouping_LeavesTheTabsWhereTheyAre_AndForgetsTheGroup()
    {
        var (tabs, groups) = Strip("a b c");
        var prod = groups.GetOrCreate("prod", "Pink");
        groups.SetGroup(tabs[0], prod);
        groups.SetGroup(tabs[1], prod);

        groups.Ungroup(prod);

        Order(tabs).Should().Be("a b c");
        tabs.Should().OnlyContain(t => t.Group == null && !t.IsFirstInGroup);
        groups.All.Should().BeEmpty();
        groups.Restore(prod).Should().Match<TabGroup>(g => g.Name == "prod" && g.Color == "Pink");
    }

    [AvaloniaFact]
    public void ClosingTabs_HandsTheNameOn_ThenClosesTheGroup_WhichCanBeUsedAgain()
    {
        var (tabs, groups) = Strip("a b c");
        var prod = groups.GetOrCreate("prod");
        groups.SetGroup(tabs[0], prod);
        groups.SetGroup(tabs[1], prod);
        var log = new List<string>();
        groups.MembersChanged += (_, g) => log.Add($"{g.Name}: {Order(groups.TabsIn(g))}");
        groups.Closed += (_, g) => log.Add($"{g.Name} closed");

        tabs.RemoveAt(0);
        tabs[0].IsFirstInGroup.Should().BeTrue();
        tabs.RemoveAt(0);
        groups.All.Should().Equal(prod);
        groups.SetGroup(tabs[0], prod);

        log.Should().Equal("prod: b", "prod: ", "prod closed", "prod: c");
    }

    [AvaloniaFact]
    public void MovingATabBetweenGroups_TellsOfEachOnce_WhenItIsDone()
    {
        var (tabs, groups) = Strip("a b c d");
        var prod = groups.GetOrCreate("prod");
        var staging = groups.GetOrCreate("staging");
        groups.SetGroup(tabs[0], prod);
        groups.SetGroup(tabs[3], staging);
        var log = new List<string>();
        groups.MembersChanged += (_, g) => { ShouldBeInOrder(tabs); log.Add($"{g.Name}: {Order(groups.TabsIn(g))}"); };
        groups.Closed += (_, g) => log.Add($"{g.Name} closed");

        groups.SetGroup(tabs[0], staging);
        groups.SetGroup(Named(tabs, "b"), null);

        log.Should().Equal("prod: ", "staging: d a", "prod closed");
    }

    [AvaloniaFact]
    public void ATabThatHasClosed_IsNotGrouped()
    {
        var (tabs, groups) = Strip("a");
        var gone = Tab("gone");

        groups.SetGroup(gone, groups.GetOrCreate("prod"));

        gone.Group.Should().BeNull();
        Order(tabs).Should().Be("a");
    }

    [AvaloniaFact]
    public void AnyMixOfChanges_KeepsGroupsTogether()
    {
        var random = new Random(723);
        SessionTabViewModel? active = null;
        var tabs = new ObservableCollection<SessionTabViewModel>();
        var groups = new TabGroups(tabs, () => active);

        for (var step = 0; step < 1000; step++)
        {
            SessionTabViewModel Any() => tabs[random.Next(tabs.Count)];
            TabGroup? group = random.Next(4) is var g && g < 3 ? groups.GetOrCreate($"g{g}") : null;
            switch (random.Next(tabs.Count < 4 ? 1 : 10))
            {
                case 0: groups.Add(Tab($"t{step}"), group); break;
                case 1: tabs.Remove(Any()); break;
                case 2: groups.Ungroup(groups.GetOrCreate("g0")); break;
                case 3: groups.Rename(groups.GetOrCreate("g1"), "g2"); break;
                case 4 when tabs[0] != tabs[^1]: groups.Replace(Any() is var old && old != tabs[^1] ? old : tabs[0], tabs[^1]); break;
                case 5: groups.SetGroup(Any(), group); break;
                case 6: groups.MoveTab(Any(), random.Next(-1, tabs.Count + 2), group); break;
                case 7: groups.Step(Any(), random.Next(2) * 2 - 1); break;
                case 8 when group is not null: groups.MoveGroup(group, random.Next(-1, tabs.Count + 2)); break;
                case 9 when group is not null: groups.StepGroup(group, random.Next(2) * 2 - 1); break;
            }
            ShouldBeInOrder(tabs);
            active = tabs.Count > 0 ? Any() : null;
        }
    }

    // ─── Opening, closing, reconnecting and reattaching ────────────────────

    private sealed class Main
    {
        public Mock<ISessionManager> Sessions { get; } = new();
        public List<IProtocolSession> Live { get; } = [];
        public MainViewModel Vm { get; }

        public Main()
        {
            var store = new Mock<IProfileStore>();
            store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
            Sessions.Setup(s => s.ActiveSessions).Returns(() => [.. Live]);
            Sessions.Setup(s => s.CloseAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                .Returns((Guid id, CancellationToken _) =>
                {
                    End(Live.Single(s => s.SessionId == id), byRequest: true);
                    return Task.CompletedTask;
                });
            Vm = new MainViewModel(Sessions.Object, new ConnectionTreeViewModel(store.Object, Sessions.Object,
                Mock.Of<IProtocolRegistry>(), new NoComPorts()));
        }

        public SessionTabViewModel Open(ConnectionProfile profile)
        {
            var session = Session(profile);
            Live.Add(session);
            Sessions.Raise(s => s.SessionOpened += null, Sessions.Object, new SessionEventArgs { Session = session });
            Dispatcher.UIThread.RunJobs();
            return Vm.Tabs.Single(t => t.SessionId == session.SessionId);
        }

        public void End(IProtocolSession session, bool byRequest)
        {
            Live.Remove(session);
            Sessions.Raise(s => s.SessionClosed += null, Sessions.Object, new SessionEventArgs { Session = session, EndedByRequest = byRequest });
        }
    }

    [AvaloniaFact]
    public async Task Reconnecting_KeepsTheGroup_WhichStaysOpenThroughout()
    {
        var main = new Main();
        var vm = main.Vm;
        vm.KeepEndedTabsOpen = true;
        var profile = Profile("web");
        var ended = main.Open(profile);
        main.Open(Profile("other"));
        var prod = vm.Groups.GetOrCreate("prod");
        vm.Groups.SetGroup(ended, prod);
        main.End(main.Live[0], byRequest: false);
        Dispatcher.UIThread.RunJobs();
        ended.IsEnded.Should().BeTrue();
        var closed = 0;
        vm.Groups.Closed += (_, _) => closed++;
        SessionTabViewModel? fresh = null;
        main.Sessions.Setup(s => s.OpenAsync(profile.Id, It.IsAny<CancellationToken>()))
            .Returns(() => { fresh = main.Open(profile); return Task.FromResult(main.Live[^1]); });

        await ended.ReconnectCommand.ExecuteAsync(null);
        Dispatcher.UIThread.RunJobs();

        vm.Tabs.Should().HaveCount(2).And.NotContain(ended);
        vm.Tabs[0].Should().BeSameAs(fresh);
        fresh!.Group.Should().BeSameAs(prod);
        vm.ActiveTab.Should().BeSameAs(fresh);
        closed.Should().Be(0, "the group never had no tabs");
        ShouldBeInOrder(vm.Tabs);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reattaching_GoesBackToTheGroup_EvenOneUngroupedSince(bool ungroup)
    {
        var main = new Main();
        var vm = main.Vm;
        var first = main.Open(Profile("one", "Detach"));
        var second = main.Open(Profile("two"));
        main.Open(Profile("other"));
        var prod = vm.Groups.GetOrCreate("prod", "Pink");
        vm.Groups.SetGroup(first, prod);
        vm.Groups.SetGroup(second, prod);

        await vm.CloseTabCommand.ExecuteAsync(first);
        if (ungroup) vm.Groups.Ungroup(prod);
        vm.PickDetachedSessionAsync = items => Task.FromResult<DetachedSessionItem?>(items[0]);
        await vm.ReattachCommand.ExecuteAsync(null);

        var back = Named(vm.Tabs, "one");
        back.Group.Should().Match<TabGroup>(g => g.Name == "prod" && g.Color == "Pink");
        vm.ActiveTab.Should().BeSameAs(back);
        Order(vm.Tabs).Should().Be(ungroup ? "two other one" : "two one other");
        ShouldBeInOrder(vm.Tabs);
    }

    [AvaloniaFact]
    public async Task CloseAll_FollowsEachOnClose_AndStopsWhenAQuestionIsCancelled()
    {
        var main = new Main();
        var vm = main.Vm;
        var prod = vm.Groups.GetOrCreate("prod");
        foreach (var (name, onClose) in new[] { ("closes", "Close"), ("detaches", "Detach"), ("asks", "Ask"), ("last", "Close") })
            vm.Groups.SetGroup(main.Open(Profile(name, onClose)), prod);
        main.Open(Profile("outside"));
        var answer = CloseSessionChoice.Cancel;
        vm.ConfirmCloseAsync = _ => Task.FromResult(answer);

        await vm.CloseGroupAsync(prod);
        Dispatcher.UIThread.RunJobs();

        Order(vm.Tabs).Should().Be("asks last outside");
        vm.DetachedSessions.Should().ContainSingle();

        answer = CloseSessionChoice.Close;
        await vm.CloseGroupAsync(prod);
        Dispatcher.UIThread.RunJobs();

        Order(vm.Tabs).Should().Be("outside");
    }

    // ─── Names, menus and looks ────────────────────────────────────────────

    [AvaloniaFact]
    public void TheTabsAccessibleName_IncludesItsGroup_AndFollowsARename()
    {
        var (tabs, groups) = Strip("web");
        var changes = 0;
        tabs[0].PropertyChanged += (_, e) => { if (e.PropertyName == nameof(SessionTabViewModel.AccessibleName)) changes++; };

        groups.SetGroup(tabs[0], groups.GetOrCreate("prod"));
        tabs[0].AccessibleName.Should().Be($"{tabs[0].Title}, group prod");
        changes.Should().BePositive();

        changes = 0;
        groups.Rename(tabs[0].Group!, "live");
        tabs[0].AccessibleName.Should().Be($"{tabs[0].Title}, group live");
        changes.Should().Be(1);
    }

    private static MenuItem Entry(ItemsControl menu, string header) =>
        menu.Items.OfType<MenuItem>().Single(i => (i.Header as string ?? (i.Header as TextBlock)?.Text) == header);

    private static void Choose(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [AvaloniaFact]
    public void TheTabsMenu_ListsTheGroups_AndRemovesFromOne()
    {
        var (tabs, groups) = Strip("a b");
        groups.GetOrCreate("prod");
        groups.GetOrCreate("my_group");
        SessionTabViewModel? asked = null;
        ContextMenu Menu() => TabHeaderMenu.Build(tabs[1], groups, _ => { }, t => asked = t, _ => { });

        var menu = Menu();
        Entry(menu, "Remove from Group").IsVisible.Should().BeFalse();
        Choose(Entry(Entry(menu, "Add to Group"), "my_group"));
        tabs[1].Group!.Name.Should().Be("my_group");

        menu = Menu();
        Entry(menu, "Add to Group").Items.OfType<MenuItem>().Where(i => i.IsChecked).Should().Equal(Entry(Entry(menu, "Add to Group"), "my_group"));
        Entry(menu, "Remove from Group").IsVisible.Should().BeTrue();
        Choose(Entry(menu, "Remove from Group"));
        tabs[1].Group.Should().BeNull();

        Choose(Entry(Entry(menu, "Add to Group"), "New Group…"));
        asked.Should().BeSameAs(tabs[1]);
    }

    [AvaloniaFact]
    public void TheGroupsMenu_ActsOnTheGroup()
    {
        var (tabs, groups) = Strip("a");
        var prod = groups.GetOrCreate("prod", "Teal");
        var log = new List<string>();
        // Built before the tab is in a group, as it is for a real tab.
        var menu = TabGroupMenu.Build(tabs[0], g => log.Add($"rename {g}"), g => log.Add($"ungroup {g}"), g => log.Add($"close {g}"));
        Choose(Entry(menu, "Ungroup"));
        groups.SetGroup(tabs[0], prod);

        Choose(Entry(menu, "Rename Group…"));
        Choose(Entry(menu, "Ungroup"));
        Choose(Entry(menu, "Close All Tabs"));
        Choose(Entry(Entry(menu, "Group Colour"), "Purple"));

        log.Should().Equal("rename prod", "ungroup prod", "close prod");
        prod.Color.Should().Be("Purple");
        prod.ColorKey.Should().Be("PolyTerm.TabColor.Purple");
    }

    [AvaloniaFact]
    public void TheRealTabStrip_KeepsTheActiveTabAndFocus_WhenItIsGrouped()
    {
        ThemeTestHost.FluentApp();
        var main = new Main();
        var vm = main.Vm;
        foreach (var name in new[] { "a", "b", "c", "d" }) main.Open(Profile(name));
        var window = new MainWindow { Width = 1200, Height = 500 };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = vm;
        window.Show();
        var strip = window.GetVisualDescendants().OfType<TabControl>().First();
        var prod = vm.Groups.GetOrCreate("prod", "Teal");
        vm.Groups.SetGroup(Named(vm.Tabs, "b"), prod);
        try
        {
            foreach (var (name, order) in new[] { ("d", "a b d c"), ("a", "b d a c") })
            {
                var active = vm.ActiveTab = Named(vm.Tabs, name);
                Dispatcher.UIThread.RunJobs();
                Surface().Focus();
                var changes = 0;
                vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MainViewModel.ActiveTab)) changes++; };

                vm.Groups.SetGroup(active, prod);
                Dispatcher.UIThread.RunJobs();

                Order(vm.Tabs).Should().Be(order);
                changes.Should().Be(0);
                strip.SelectedItem.Should().BeSameAs(active);
                Surface().IsKeyboardFocusWithin.Should().BeTrue();
            }

            var chips = window.GetVisualDescendants().OfType<TabGroupChip>().Where(c => c.IsVisible).ToList();
            var chip = chips.Should().ContainSingle().Subject;
            ((SessionTabViewModel)chip.DataContext!).Profile.Name.Should().Be("b");
            chip.ContextMenu.Should().NotBeNull("the menu has to be there although the name was hidden when the tab loaded");
            chip.Background.Should().NotBeNull();
            foreach (var item in strip.GetVisualDescendants().OfType<TabItem>())
                ((ISolidColorBrush?)item.BorderBrush)?.Color.Should()
                    .Be(((SessionTabViewModel)item.DataContext!).Group is null ? null : ((ISolidColorBrush)chip.Background!).Color);

            // Clicking the name selects its tab.
            var at = chip.TranslatePoint(new Point(chip.Bounds.Width / 2, chip.Bounds.Height / 2), window)!.Value;
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            vm.ActiveTab!.Profile.Name.Should().Be("b");
        }
        finally
        {
            window.OpenSessions = () => 0;
            window.Close();
        }

        TerminalSurface Surface() => strip.GetVisualDescendants().OfType<TerminalSurface>().First();
    }

    [AvaloniaFact]
    public void TheGroupsName_CanBeRead_InEveryThemeAndColour()
    {
        var baseColors = ThemeTestHost.Base();
        var unreadable = new List<string>();
        foreach (var theme in ThemeTestHost.BuiltInAndTestThemes(baseColors, new ListLogger()))
            foreach (var (variant, dark) in new[] { (theme.Dark, true), (theme.Light, false) })
            {
                if (variant is null) continue;
                Color Get(string name) => variant.Overrides.TryGetValue(name, out var own) ? own : baseColors.Get(name, dark)!.Value;
                var window = ColorContrast.Over(Get(ThemeBase.WindowBackground), baseColors.Window(dark));
                foreach (var name in TabColors.All)
                {
                    var under = ColorContrast.Over(Get(TabColors.ResourceKey(name)!), window);
                    var ratio = ColorContrast.Ratio(TabGroupChip.ReadableOn(under, window, baseColors.PrimaryText(dark)), under);
                    if (ratio < ColorContrast.Text) unreadable.Add($"{theme.Id} {(dark ? "dark" : "light")} {name}: {ratio:0.00}:1");
                }
            }

        unreadable.Should().BeEmpty();
    }
}
