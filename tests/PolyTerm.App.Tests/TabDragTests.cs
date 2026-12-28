using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Moving tabs and tab groups by hand (issue #727): the rules, the keys, and real drags on the real tab strip.</summary>
public sealed class TabDragTests
{
    private static SessionTabViewModel Tab(string name) => new(Session(name));

    private static IProtocolSession Session(string name)
    {
        var id = Guid.NewGuid();
        var profile = new ConnectionProfile { Name = name, ProtocolId = "ssh" };
        var terminal = Mock.Of<ITerminalChannel>(t => t.TerminalType == "xterm-256color");
        return Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile
            && s.State == SessionState.Connected && s.Terminal == terminal);
    }

    /// <summary>
    /// Opens a tab for each letter of <paramref name="layout"/>, such as "a [b c] d": brackets are a group, called g1, g2
    /// and so on from the left.
    /// </summary>
    private static void Fill(TabGroups groups, Action<string, TabGroup?> add, string layout)
    {
        TabGroup? group = null;
        var made = 0;
        foreach (var c in layout)
        {
            if (c == '[') group = groups.GetOrCreate($"g{++made}");
            else if (c == ']') group = null;
            else if (c != ' ') add(c.ToString(), group);
        }
    }

    private static (ObservableCollection<SessionTabViewModel> Tabs, TabGroups Groups) Strip(string layout)
    {
        var tabs = new ObservableCollection<SessionTabViewModel>();
        var groups = new TabGroups(tabs, () => null);
        Fill(groups, (name, group) => groups.Add(Tab(name), group), layout);
        return (tabs, groups);
    }

    /// <summary>The strip in the form <see cref="Fill"/> takes.</summary>
    private static string Layout(IReadOnlyList<SessionTabViewModel> tabs) => string.Join(" ", tabs.Select((t, i) =>
        (t.Group is not null && (i == 0 || tabs[i - 1].Group != t.Group) ? "[" : "") + t.Profile.Name
        + (t.Group is not null && (i == tabs.Count - 1 || tabs[i + 1].Group != t.Group) ? "]" : "")));

    private static SessionTabViewModel Named(IEnumerable<SessionTabViewModel> tabs, string name) => tabs.Single(t => t.Profile.Name == name);

    // ─── The rules ─────────────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData("a b c", "a", 3, null, "b c a")]
    [InlineData("a b c", "c", 0, null, "c a b")]
    [InlineData("a [b c] d", "a", 4, "g1", "[b c] d a")]       // not next to the group it asks for
    [InlineData("a [b c] d", "a", 3, "g1", "[b c a] d")]
    [InlineData("a [b c] d", "a", 3, null, "[b c] a d")]
    [InlineData("a [b c] d", "a", 2, null, "[b a c] d")]       // between two of a group it always joins
    [InlineData("a [b c] d", "c", 3, null, "a [b] c d")]       // leaves without moving
    [InlineData("a [b c] d", "c", 1, "g1", "a [c b] d")]
    [InlineData("a [b] c", "b", 3, null, "a c [b]")]           // the only one keeps its group
    [InlineData("[a] b [c d]", "a", 3, null, "b [c a d]")]     // unless it joins another
    [InlineData("[a b] [c d]", "a", 2, "g2", "[b] [a c d]")]
    public void MovingATab(string before, string tab, int gap, string? group, string after)
    {
        var (tabs, groups) = Strip(before);

        groups.MoveTab(Named(tabs, tab), gap, group is null ? null : groups.Find(group));

        Layout(tabs).Should().Be(after);
    }

    [AvaloniaTheory]
    [InlineData("a [b c] d e", 0, "[b c] a d e")]
    [InlineData("a [b c] d e", 5, "a d e [b c]")]
    [InlineData("a [b c] d e", 2, "a [b c] d e")]
    [InlineData("[a b] c [d e f]", 4, "c [a b] [d e f]")]      // not into another group: to its nearer end
    [InlineData("[a b] c [d e f]", 5, "c [d e f] [a b]")]
    public void MovingAGroup(string before, int gap, string after)
    {
        var (tabs, groups) = Strip(before);

        groups.MoveGroup(groups.Find("g1")!, gap);

        Layout(tabs).Should().Be(after);
    }

    [AvaloniaFact]
    public void Steps_GoThroughAGroup_AndBackTheSameWay()
    {
        var (tabs, groups) = Strip("x a [b c] d");
        var x = Named(tabs, "x");
        string[] places = ["x a [b c] d", "a x [b c] d", "a [x b c] d", "a [b x c] d", "a [b c x] d", "a [b c] x d", "a [b c] d x"];

        foreach (var place in places.Skip(1).Append(places[^1]))
        {
            groups.Step(x, 1);
            Layout(tabs).Should().Be(place);
        }
        foreach (var place in places.Reverse().Skip(1).Append(places[0]))
        {
            groups.Step(x, -1);
            Layout(tabs).Should().Be(place);
        }
    }

    [AvaloniaFact]
    public void AGroupsOnlyTab_StepsAsAGroup_WhichStaysOpen()
    {
        var (tabs, groups) = Strip("[a] b [c d]");
        var closed = 0;
        groups.Closed += (_, _) => closed++;

        foreach (var place in new[] { "b [a] [c d]", "b [c d] [a]", "b [c d] [a]" })
        {
            groups.Step(Named(tabs, "a"), 1);
            Layout(tabs).Should().Be(place);
        }
        foreach (var place in new[] { "b [a] [c d]", "[a] b [c d]", "[a] b [c d]" })
        {
            groups.StepGroup(groups.Find("g1")!, -1);
            Layout(tabs).Should().Be(place);
        }
        closed.Should().Be(0);
    }

    // ─── Where the pointer is ──────────────────────────────────────────────

    // Two rows: three tabs, then two.
    private static readonly Rect[] s_rows =
        [new(0, 0, 100, 32), new(100, 0, 100, 32), new(200, 0, 100, 32), new(0, 32, 100, 32), new(100, 32, 100, 32)];

    [Theory]
    [InlineData(20, 10, 0, 0, 0)]
    [InlineData(80, 10, 1, 0, 0)]
    [InlineData(280, 10, 3, 2, 2)]
    [InlineData(330, 10, 3, null, 2)]     // past the end of the first row
    [InlineData(20, 40, 3, 3, 3)]
    [InlineData(-5, 40, 3, null, 3)]      // the line is at the start of the second row, not the end of the first
    [InlineData(300, 40, 5, null, 4)]
    [InlineData(180, -5, 2, 1, 1)]        // a little off the strip
    public void Hit_FindsTheTabAndTheNearestGap(double x, double y, int gap, int? tab, int beside) =>
        TabDrag.Hit(s_rows, 350, new Point(x, y)).Should().Be(new TabDrag.Target(gap, tab, beside));

    [Theory]
    [InlineData(50, 90)]
    [InlineData(50, -30)]
    [InlineData(-30, 10)]
    [InlineData(380, 10)]
    public void Hit_IsNothing_OffTheStrip(double x, double y) =>
        TabDrag.Hit(s_rows, 350, new Point(x, y)).Should().BeNull();

    // ─── The keys' actions ─────────────────────────────────────────────────

    [AvaloniaFact]
    public void TheActions_ApplyWhileThereIsAnotherTab_AndForAGroupWhileTheTabHasOne()
    {
        var vm = ActionTestHost.MakeViewModel();
        var registry = new ActionRegistry(vm, new ActionTestHost().Handlers);
        bool Tabs() => registry["action.tab.moveLeft"].IsEnabled && registry["action.tab.moveRight"].IsEnabled;
        bool Group() => registry["action.tabGroup.moveLeft"].IsEnabled || registry["action.tabGroup.moveRight"].IsEnabled;

        var tab = ActionTestHost.MakeTab();
        vm.Groups.Add(tab);
        vm.ActiveTab = tab;
        Tabs().Should().BeFalse("the keys go to the terminal while there is nothing to move past");

        vm.Groups.Add(ActionTestHost.MakeTab());
        Tabs().Should().BeTrue();
        Group().Should().BeFalse();

        vm.Groups.SetGroup(tab, vm.Groups.GetOrCreate("prod"));
        Group().Should().BeTrue();

        vm.Tabs.RemoveAt(1);
        Tabs().Should().BeFalse();
        Group().Should().BeFalse();
        registry.Detach();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheKeys_ReachTheWindowFromATerminal_OnlyWhileTheActionApplies(bool applies)
    {
        var sent = new List<string>();
        var terminal = new Mock<ITerminalChannel>();
        terminal.Setup(t => t.SendInputAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Callback((ReadOnlyMemory<byte> data, CancellationToken _) => sent.Add(System.Text.Encoding.ASCII.GetString(data.Span)));
        var surface = new TerminalSurface { Channel = terminal.Object };
        var window = new Window { Width = 600, Height = 300, Content = surface };
        SurfaceShortcuts.SetTable(window, new ShortcutTable([KeyGesture.Parse("Ctrl+Shift+PageUp")], (_, _) => { }, (_, _) => applies));
        var reached = 0;
        window.KeyDown += (_, e) => { if (e.Key == Key.PageUp && !e.Handled) reached++; };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        surface.Focus();
        sent.Clear();

        window.KeyPressQwerty(PhysicalKey.PageUp, RawInputModifiers.Control | RawInputModifiers.Shift);
        reached.Should().Be(applies ? 1 : 0);
        sent.Should().Equal(applies ? [] : ["\x1b[5~"]);

        sent.Clear();
        window.KeyPressQwerty(PhysicalKey.PageUp, RawInputModifiers.None);
        sent.Should().Equal("\x1b[5~");
        window.Close();
    }

    // ─── Real drags ────────────────────────────────────────────────────────

    private sealed class NoComPorts : IComPortWatcher
    {
        public IReadOnlyList<PolyTerm.Protocols.Serial.DetectedComPort> CurrentPorts { get; } = [];
#pragma warning disable CS0067
        public event EventHandler? PortsChanged;
#pragma warning restore CS0067
    }

    /// <summary>The real main window, with a tab for each letter of a layout.</summary>
    private sealed class Main : IDisposable
    {
        public MainViewModel Vm { get; }
        public MainWindow Window { get; }
        public TabControl Strip { get; }

        public Main(string layout)
        {
            ThemeTestHost.FluentApp();
            var sessions = new Mock<ISessionManager>();
            sessions.Setup(s => s.ActiveSessions).Returns([]);
            var store = new Mock<IProfileStore>();
            store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
            Vm = new MainViewModel(sessions.Object, new ConnectionTreeViewModel(store.Object, sessions.Object,
                Mock.Of<IProtocolRegistry>(), new NoComPorts()));
            Fill(Vm.Groups, (name, group) => Vm.Groups.Add(Tab(name), group), layout);
            Vm.ActiveTab = Vm.Tabs[0];
            Window = new MainWindow { Width = 1200, Height = 500 };
            // Not the window's own DataContext, as its menu bar needs the app's themes.
            Window.FindControl<Grid>("MainContentGrid")!.DataContext = Vm;
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Strip = Window.GetVisualDescendants().OfType<TabControl>().First();
        }

        public TerminalSurface Surface => Strip.GetVisualDescendants().OfType<TerminalSurface>().First();
        public TabItem Header(string name) => (TabItem)Strip.ContainerFromItem(Named(Vm.Tabs, name))!;
        public TabDrag.DropLine? Line => Window.GetVisualDescendants().OfType<TabDrag.DropLine>().SingleOrDefault(l => l.IsVisible);

        /// <summary>A point on a tab, <paramref name="part"/> of the way along it.</summary>
        public Point On(string name, double part)
        {
            var header = Header(name);
            return header.TranslatePoint(new Point(header.Bounds.Width * part, header.Bounds.Height / 2), Window)!.Value;
        }

        /// <summary>On the tab's title: a narrow tab is mostly its icon and its close button.</summary>
        public Point OnTitle(string name) =>
            Middle(Header(name).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == name));

        public Point OnGroupName(string name) =>
            Middle(Header(name).GetVisualDescendants().OfType<TabGroupChip>().Single());

        private Point Middle(Control control) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;

        public void Press(Point at) => Window.MouseDown(at, MouseButton.Left);

        public void MoveTo(Point at)
        {
            Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();
        }

        public void Release(Point at)
        {
            Window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        public void Drag(Point from, Point to)
        {
            Press(from);
            MoveTo(new Point((from.X + to.X) / 2, from.Y));
            MoveTo(to);
            Release(to);
        }

        public void Dispose()
        {
            Window.OpenSessions = () => 0;
            Window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("a b c", "a", "c", 0.9, "b c a")]
    [InlineData("a b c", "a", "c", 0.1, "b a c")]
    [InlineData("a b c", "c", "a", 0.1, "c a b")]
    [InlineData("a [b c] d", "a", "c", 0.9, "[b c a] d")]
    [InlineData("a [b c] d", "a", "d", 0.1, "[b c] a d")]
    [InlineData("a [b c] d", "d", "b", 0.1, "a [d b c]")]
    [InlineData("a [b c] d", "c", "d", 0.1, "a [b] c d")]
    [InlineData("a [b c] d", "b", "a", 0.9, "a b [c] d")]
    [InlineData("a b c", "a", "a", 0.9, "a b c")]
    public void DraggingATab(string before, string tab, string onto, double part, string after)
    {
        using var main = new Main(before);
        main.Drag(main.OnTitle(tab), main.On(onto, part));

        Layout(main.Vm.Tabs).Should().Be(after);
        main.Vm.ActiveTab.Should().BeSameAs(Named(main.Vm.Tabs, tab), "pressing a tab selects it, and moving it keeps it so");
        main.Strip.SelectedItem.Should().BeSameAs(main.Vm.ActiveTab);
        main.Surface.IsKeyboardFocusWithin.Should().BeTrue("typing goes on in the terminal");
    }

    [AvaloniaFact]
    public void DraggingATabPastTheLast_TakesItOutOfItsGroup()
    {
        using var main = new Main("a [b c]");
        main.Drag(main.OnTitle("c"), main.On("c", 1) + new Point(80, 0));
        Layout(main.Vm.Tabs).Should().Be("a [b] c");
    }

    [AvaloniaFact]
    public void DraggingAGroupsName_MovesTheGroup()
    {
        using var main = new Main("a [b c] d");
        main.Drag(main.OnGroupName("b"), main.On("d", 0.9));
        Layout(main.Vm.Tabs).Should().Be("a d [b c]");
    }

    [AvaloniaFact]
    public void TheLine_ShowsWhereADropGoes_AndOnlyWhereItChangesSomething()
    {
        using var main = new Main("a b c");
        main.Press(main.OnTitle("a"));
        main.Line.Should().BeNull();
        main.MoveTo(main.On("c", 0.9));
        main.Line.Should().NotBeNull();
        main.Header("a").Opacity.Should().BeLessThan(1);
        Layout(main.Vm.Tabs).Should().Be("a b c", "nothing moves before the drop");

        main.MoveTo(main.On("b", 0.1));
        main.Line.Should().BeNull("it is there already");
        main.MoveTo(new Point(main.On("c", 0.9).X, 400));
        main.Line.Should().BeNull("that is off the strip");
        main.Release(new Point(main.On("c", 0.9).X, 400));

        Layout(main.Vm.Tabs).Should().Be("a b c");
        main.Header("a").Opacity.Should().Be(1);
    }

    [AvaloniaFact]
    public void Escape_CancelsADrag()
    {
        using var main = new Main("a b c");
        main.Press(main.OnTitle("a"));
        main.MoveTo(main.On("c", 0.9));

        main.Window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        main.Line.Should().BeNull();
        main.MoveTo(main.On("c", 0.8));
        main.Line.Should().BeNull("it stays cancelled while the button is down");
        main.Release(main.On("c", 0.9));

        Layout(main.Vm.Tabs).Should().Be("a b c");
    }

    [AvaloniaFact]
    public void ATabThatClosesDuringItsDrag_IsLeftAlone()
    {
        using var main = new Main("a b c");
        main.Press(main.OnTitle("a"));
        main.MoveTo(main.On("c", 0.5));
        main.Vm.Tabs.Remove(Named(main.Vm.Tabs, "a"));
        Dispatcher.UIThread.RunJobs();

        main.Release(main.On("c", 0.9));

        Layout(main.Vm.Tabs).Should().Be("b c");
        main.Line.Should().BeNull();
    }

    [AvaloniaFact]
    public void AShakyClick_OrADragOnTheCloseButton_MovesNothing()
    {
        using var main = new Main("a b c");
        var at = main.OnTitle("b");
        main.Drag(at, at + new Point(TabDrag.Threshold - 1, 0));
        var close = main.Header("a").GetVisualDescendants().OfType<Button>().Single();
        main.Drag(close.TranslatePoint(new Point(3, 3), main.Window)!.Value, main.On("c", 0.9));
        Layout(main.Vm.Tabs).Should().Be("a b c");
    }
}
