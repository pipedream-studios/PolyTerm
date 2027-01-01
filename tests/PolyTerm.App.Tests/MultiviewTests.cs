using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Several terminals on show at once (issue #607), in the real main window: which, where, how big, and which has the keyboard.</summary>
public sealed class MultiviewTests : IDisposable
{
    /// <summary>A terminal that notes what is sent to it and the last size it was given.</summary>
    private sealed class FakeTerminal : ITerminalChannel
    {
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public string TerminalType => "xterm-256color";
        public string Sent { get; private set; } = "";
        public List<(int Cols, int Rows)> Sizes { get; } = [];

        public void Print(string text) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes(text));

        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Sent += Encoding.UTF8.GetString(data.Span);
            return default;
        }

        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default)
        {
            Sizes.Add((cols, rows));
            return default;
        }
    }

    private readonly Mock<ISessionManager> _sessions = new();
    private readonly Dictionary<SessionTabViewModel, FakeTerminal> _terminals = [];
    private readonly MainViewModel _vm;
    private readonly MainWindow _window;

    public MultiviewTests()
    {
        ThemeTestHost.FluentApp();
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var ports = Mock.Of<IComPortWatcher>(w => w.CurrentPorts == Array.Empty<PolyTerm.Protocols.Serial.DetectedComPort>());
        _vm = new MainViewModel(_sessions.Object,
            new ConnectionTreeViewModel(store.Object, _sessions.Object, Mock.Of<IProtocolRegistry>(), ports));
        _window = new MainWindow { Width = 1400, Height = 900, Quitting = { OpenSessions = () => 0 } };
        _window.FindControl<Grid>("MainContentGrid")!.DataContext = _vm;
        _window.FindControl<BroadcastBar>("Broadcast")!.DataContext = _vm;
        _window.Show();
    }

    public void Dispose() => _window.Close();

    private SessionTabViewModel Open(string name, string? group = null, bool desktop = false, bool serial = false)
    {
        var id = Guid.NewGuid();
        var profile = new ConnectionProfile { Name = name, ProtocolId = desktop ? "vnc" : serial ? "serial" : "ssh" };
        _sessions.Setup(s => s.AcceptsBroadcast(id)).Returns(() => !serial && !desktop);
        var terminal = desktop ? null : new FakeTerminal();
        var session = Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile
            && s.State == SessionState.Connected && s.Terminal == terminal
            && s.Framebuffer == (desktop ? Mock.Of<IFramebufferChannel>() : null));
        _sessions.Setup(s => s.CloseAsync(id, It.IsAny<CancellationToken>())).Returns(() =>
        {
            _sessions.Raise(s => s.SessionClosed += null, _sessions.Object, new SessionEventArgs { Session = session, EndedByRequest = true });
            return Task.CompletedTask;
        });
        _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = session });
        Settle();
        var tab = _vm.Tabs.Single(t => t.SessionId == id);
        if (terminal is not null) _terminals[tab] = terminal;
        if (group is not null) _vm.Groups.SetGroup(tab, _vm.Groups.GetOrCreate(group));
        Settle();
        return tab;
    }

    private void Close(SessionTabViewModel tab)
    {
        _sessions.Object.CloseAsync(tab.SessionId, TestContext.Current.CancellationToken);
        Settle();
    }

    private void Toggle()
    {
        _vm.Multiview.Toggle();
        Settle();
    }

    private void Activate(SessionTabViewModel tab)
    {
        _vm.ActiveTab = tab;
        Settle();
    }

    private void Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            _window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private T[] All<T>() where T : Visual => _window.GetVisualDescendants().OfType<T>().ToArray();

    private MultiviewTile Tile(SessionTabViewModel tab) => All<MultiviewTile>().Single(t => t.Tab == tab);

    private static TerminalSurface Surface(MultiviewTile tile) => tile.GetVisualDescendants().OfType<TerminalSurface>().Single();

    /// <summary>What the tiles show, in order, with a * after the active one.</summary>
    private string Shown() => string.Join(" ", All<MultiviewTile>().Select(t => t.Tab!.Profile.Name + (t.IsActive ? "*" : "")));

    /// <summary>The name of the terminal that has the keyboard, or what else has it.</summary>
    private string Keyboard => _window.FocusManager?.GetFocusedElement() switch
    {
        TerminalSurface { DataContext: SessionTabViewModel tab } => tab.Profile.Name,
        null => "nothing",
        var other => other.GetType().Name,
    };

    private void Click(Visual target, int times = 1)
    {
        var at = target.TranslatePoint(new Point(20, target.Bounds.Height / 2), _window)!.Value;
        for (var i = 0; i < times; i++)
        {
            _window.MouseDown(at, MouseButton.Left);
            _window.MouseUp(at, MouseButton.Left);
        }
        Settle();
    }

    [AvaloniaFact]
    public void TurnedOn_ShowsEveryTerminalOnce_AndOnlyTheActiveOneHasTheKeyboard()
    {
        Open("a");
        var b = Open("b");
        Open("c");
        Activate(b);

        Toggle();

        Shown().Should().Be("a b* c");
        All<TerminalSurface>().Should().HaveCount(3, "the tab's own terminal has gone while its tile shows");
        Keyboard.Should().Be("b");
        _window.KeyTextInput("x");
        _terminals.Values.Select(t => t.Sent).Should().Equal("", "x", "");
    }

    [AvaloniaFact]
    public void TurnedOff_ShowsTheActiveTerminalAlone_AtItsFullSizeAgain()
    {
        Open("a");
        var b = Open("b");
        var full = _terminals[b].Sizes[^1];

        Toggle();
        var tiled = _terminals[b].Sizes[^1];
        tiled.Cols.Should().BeLessThan(full.Cols);
        Toggle();

        All<MultiviewTile>().Should().BeEmpty();
        var surface = All<TerminalSurface>().Should().ContainSingle().Subject;
        surface.DataContext.Should().Be(b);
        _terminals[b].Sizes[^1].Should().Be(full);
        Keyboard.Should().Be("b");
    }

    [AvaloniaFact]
    public void ATerminalIsSizedOnce_WhenTheTilesAppear()
    {
        Open("a");
        Open("b");
        foreach (var terminal in _terminals.Values) terminal.Sizes.Clear();

        Toggle();

        _terminals.Values.Should().AllSatisfy(t => t.Sizes.Distinct().Should().ContainSingle());
    }

    [AvaloniaFact]
    public void TitlesAndScreens_SurviveGoingInAndOut()
    {
        var a = Open("a");
        var b = Open("b");
        _terminals[a].Print("\u001b]0;title-a\u0007");
        _terminals[b].Print("\u001b]0;title-b\u0007");
        Settle();

        Toggle();
        a.Title.Should().Be("title-a");
        b.Title.Should().Be("title-b");
        _terminals[a].Print("\u001b]0;new-a\u0007");
        Settle();
        a.Title.Should().Be("new-a", "a terminal in the background of the tab strip is on show here");
        Toggle();
        b.Title.Should().Be("title-b");
    }

    [AvaloniaFact]
    public void ItStartsWithTheActiveTabsGroup_AndThePickerChangesIt()
    {
        var other = Open("other");
        var w1 = Open("w1", "web");
        Open("w2", "web");
        Activate(w1);

        Toggle();
        Shown().Should().Be("w1* w2");

        _vm.Multiview.Selected = _vm.Multiview.Choices[0];
        Settle();
        Shown().Should().Be("other w1* w2");

        Activate(other);
        _vm.Multiview.Selected = _vm.Multiview.Choices[1];
        Settle();
        Shown().Should().Be("w1* w2", "something it shows has to be active, or it wouldn't show");
    }

    [AvaloniaFact]
    public void ClickingATileOrItsTab_MakesItActive_WithTheKeyboard()
    {
        var a = Open("a");
        var b = Open("b");
        Toggle();

        Click(Surface(Tile(a)));
        _vm.ActiveTab.Should().Be(a);
        Shown().Should().Be("a* b");
        Keyboard.Should().Be("a");

        Click(Tile(b).Title);
        _vm.ActiveTab.Should().Be(b);
        Keyboard.Should().Be("b");

        Click(All<TabItem>().Single(i => i.DataContext == a));
        Shown().Should().Be("a* b");
        Keyboard.Should().Be("a");

        Click(Surface(Tile(a))); // Or it would be a double-click on the tab, which renames it.
        Click(All<TabItem>().Single(i => i.DataContext == a));
        Keyboard.Should().Be("a", "clicking the active tile's tab gives the keyboard back too");
    }

    [AvaloniaFact]
    public void DoubleClickingATitle_LeavesWithThatTerminal()
    {
        var a = Open("a");
        Open("b");
        Toggle();

        Click(Tile(a).Title, times: 2);

        _vm.Multiview.IsOn.Should().BeFalse();
        _vm.ActiveTab.Should().Be(a);
        All<TerminalSurface>().Should().ContainSingle().Which.DataContext.Should().Be(a);
    }

    [AvaloniaFact]
    public void ATabWithoutATile_ShowsByItself_AndTheTilesComeBack()
    {
        var a = Open("a");
        Open("b");
        var desktop = Open("desktop", desktop: true);
        Activate(a);
        Toggle();
        Shown().Should().Be("a* b");

        Activate(desktop);
        _vm.Multiview.IsOn.Should().BeTrue();
        All<MultiviewTile>().Should().BeEmpty();
        All<TerminalSurface>().Should().BeEmpty();
        All<FramebufferSurface>().Should().ContainSingle();

        Activate(a);
        Shown().Should().Be("a* b");
        All<FramebufferSurface>().Should().BeEmpty();
        Keyboard.Should().Be("a");
    }

    [AvaloniaFact]
    public void TilesFollowTheTabs_AndOnesThatStayAreKept()
    {
        var a = Open("a");
        var b = Open("b");
        Toggle();
        var (surfaceA, surfaceB) = (Surface(Tile(a)), Surface(Tile(b)));
        var left = 0;
        surfaceA.DetachedFromVisualTree += (_, _) => left++;
        surfaceB.DetachedFromVisualTree += (_, _) => left++;

        var c = Open("c");
        Shown().Should().Be("a b c*");
        Keyboard.Should().Be("c");

        _vm.Groups.MoveTab(a, 3, null);
        Settle();
        Shown().Should().Be("b c* a");
        Tile(a).Bounds.Top.Should().BeGreaterThan(Tile(b).Bounds.Top, "the third of three tiles is on the second row");

        Close(c);
        Shown().Should().Be("b a*");
        Surface(Tile(a)).Should().Be(surfaceA);
        Surface(Tile(b)).Should().Be(surfaceB);
        left.Should().Be(0);
        Keyboard.Should().Be("a");
    }

    [AvaloniaFact]
    public void ClosingATile_StaysInTheGroup_UntilItsLastOneGoes()
    {
        var w1 = Open("w1", "web");
        var w2 = Open("w2", "web");
        var other = Open("other");
        Activate(w2);
        Toggle();

        Close(w2);
        Shown().Should().Be("w1*", "the tab to its right isn't in the group");

        Close(w1);
        _vm.Multiview.IsOn.Should().BeFalse();
        _vm.ActiveTab.Should().Be(other);
        All<TerminalSurface>().Should().ContainSingle().Which.DataContext.Should().Be(other);
    }

    [AvaloniaFact]
    public void UngroupingTheGroupShown_TurnsItOff()
    {
        var w1 = Open("w1", "web");
        Open("w2", "web");
        Toggle();

        _vm.Groups.Ungroup(w1.Group!);
        Settle();

        _vm.Multiview.IsOn.Should().BeFalse();
        All<TerminalSurface>().Should().ContainSingle();
    }

    [AvaloniaFact]
    public void WhileTypingInTheBroadcastBox_ATileThatAppearsDoesNotTakeTheKeyboard()
    {
        Open("a");
        Open("b");
        Toggle();
        SurfaceFocus.SetHeldBack(_window, true);
        _window.FocusManager!.Focus(null);

        var c = Open("c");
        Activate(c);

        Shown().Should().Be("a b c*");
        Keyboard.Should().Be("nothing");
    }

    [AvaloniaFact]
    public void ItCanOnlyStart_WithATerminalOpen()
    {
        Open("desktop", "graphics", desktop: true);
        _vm.Multiview.CanStart.Should().BeFalse();
        Toggle();
        _vm.Multiview.IsOn.Should().BeFalse();

        var a = Open("a");
        Activate(_vm.Tabs[0]);
        Toggle();
        Shown().Should().Be("a*", "the active tab's group has no terminals to show");
        _vm.ActiveTab.Should().Be(a);
        _vm.Multiview.Choices.Should().ContainSingle("a group with no terminals isn't offered");
    }

    // ─── Typing in all tiles (issue #818) ─────────────────────────────────────

    private void TypeInAll()
    {
        Click(All<CheckBox>().Single(c => c.Name == "LiveSwitch"));
        _vm.Multiview.IsLive.Should().BeTrue();
    }

    private void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        _window.KeyPress(key, modifiers, PhysicalKey.None, null);
        Settle();
    }

    private void Text(string text)
    {
        _window.KeyTextInput(text);
        Settle();
    }

    /// <summary>The tiles marked as getting the typing.</summary>
    private string Marked() => string.Join(" ", All<MultiviewTile>().Where(t => t.IsLive).Select(t => t.Tab!.Profile.Name));

    [AvaloniaFact]
    public void Typing_StaysInTheActiveTile_UntilItIsSwitchedOn()
    {
        var a = Open("a");
        var b = Open("b");
        Toggle();
        _vm.Multiview.IsLive.Should().BeFalse();
        Text("1");

        TypeInAll();
        Keyboard.Should().Be("b", "switching it on is done to type");
        Marked().Should().Be("a b");
        _vm.Multiview.LiveText.Should().Be("Typing goes to both terminals at once");
        Text("2");

        Click(All<CheckBox>().Single(c => c.Name == "LiveSwitch"));
        Marked().Should().BeEmpty();
        Text("3");

        _terminals[a].Sent.Should().Be("2");
        _terminals[b].Sent.Should().Be("123");
    }

    [AvaloniaFact]
    public void WhileItIsOn_TheBarAndEachTileThatGetsTheTyping_AreFramedInTheWarningColour()
    {
        Open("a");
        var console = Open("console", serial: true);
        var b = Open("b");
        Toggle();
        IBrush? Frame(Visual within, string name) => within.GetVisualDescendants().OfType<Border>().Single(x => x.Name == name).BorderBrush;
        var before = Frame(Tile(b), "Frame");

        TypeInAll();

        _window.TryFindResource("PolyTerm.Status.Warning.Text", _window.ActualThemeVariant, out var found).Should().BeTrue();
        var warning = ((ISolidColorBrush)found!).Color;
        ((ISolidColorBrush)Frame(_window, "Bar")!).Color.Should().Be(warning);
        ((ISolidColorBrush)Frame(Tile(b), "Frame")!).Color.Should().Be(warning);
        ((ISolidColorBrush)Frame(Tile(console), "Frame")!).Color.Should().NotBe(warning);
        ((ISolidColorBrush)before!).Color.Should().NotBe(warning);
    }

    [AvaloniaFact]
    public async Task EveryKeyGoesToThemAll_AsEachExpectsIt()
    {
        var a = Open("a");
        var b = Open("b");
        Toggle();
        TypeInAll();
        _terminals[a].Print("\u001b[?1h"); // A full-screen program in the other one: application cursor keys.
        Settle();

        Text("ls");
        Press(Key.Enter);
        Press(Key.Tab);
        Press(Key.C, RawInputModifiers.Control);
        Press(Key.Up);
        await _window.Clipboard!.SetTextAsync("pasted");
        Press(Key.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control | RawInputModifiers.Shift);

        _terminals[b].Sent.Should().Be("ls\r\t\u0003\u001b[Apasted");
        _terminals[a].Sent.Should().Be("ls\r\t\u0003\u001bOApasted");
    }

    [AvaloniaFact]
    public async Task PastedText_IsMarkedOnlyWhereTheProgramAskedForThat()
    {
        var a = Open("a");
        var b = Open("b");
        Toggle();
        TypeInAll();
        _terminals[a].Print("\u001b[?2004h"); // Bracketed paste (issue #894).
        Settle();

        Text("x");
        await _window.Clipboard!.SetTextAsync("one\ntwo");
        Press(Key.V, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control | RawInputModifiers.Shift);

        _terminals[a].Sent.Should().Be("x\u001b[200~one\rtwo\u001b[201~");
        _terminals[b].Sent.Should().Be("xone\rtwo");
    }

    [AvaloniaFact]
    public void ASerialConsole_IsLeftOut_AndTypingInItStaysThere()
    {
        var a = Open("a");
        var b = Open("b");
        var console = Open("console", serial: true);
        Activate(a);
        Toggle();
        TypeInAll();
        Marked().Should().Be("a b");
        _vm.Multiview.LiveText.Should().Be("Typing goes to 2 of the 3 terminals at once");
        Text("1");

        Click(Surface(Tile(console)));
        Marked().Should().BeEmpty();
        _vm.Multiview.LiveText.Should().Be("Typing goes to this terminal only");
        Text("2");

        Click(Surface(Tile(b)));
        Marked().Should().Be("a b");
        Text("3");

        _terminals[a].Sent.Should().Be("13");
        _terminals[b].Sent.Should().Be("13");
        _terminals[console].Sent.Should().Be("2");
    }

    [AvaloniaFact]
    public void OnlyTilesOnShow_GetTheTyping()
    {
        var other = Open("other");
        var a = Open("a", "prod");
        var b = Open("b", "prod");
        Toggle();
        TypeInAll();
        Text("1");

        _terminals[a].Sent.Should().Be("1");
        _terminals[b].Sent.Should().Be("1");
        _terminals[other].Sent.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ItGoesOffWithTheTiles_AndDoesNotComeBack()
    {
        var a = Open("a");
        Open("b");
        var desktop = Open("desktop", desktop: true);
        Activate(a);
        Toggle();
        TypeInAll();

        Activate(desktop);
        _vm.Multiview.IsLive.Should().BeFalse();
        Activate(a);
        _vm.Multiview.IsShown.Should().BeTrue();
        _vm.Multiview.IsLive.Should().BeFalse();

        TypeInAll();
        Toggle();
        Toggle();
        _vm.Multiview.IsLive.Should().BeFalse();
        Keyboard.Should().Be("a", "turning it off is the user's doing, so nothing is held back");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)] // The broadcast bar goes at the same moment, having had the same group.
    public void WhenTheLastTileGoes_TheRestOfTheTypingGoesNowhere(bool broadcasting)
    {
        var other = Open("other");
        var a = Open("a", "prod");
        var b = Open("b", "prod");
        Toggle();
        if (broadcasting) _vm.BroadcastEnabled = true;
        TypeInAll();
        Text("exit");

        Close(b);
        Keyboard.Should().Be("a");
        Text("1");
        Close(a);
        _vm.ActiveTab.Should().Be(other);
        Text("2");
        Press(Key.Enter);

        _terminals[a].Sent.Should().Be("exit1");
        _terminals[other].Sent.Should().BeEmpty();

        Click(All<TerminalSurface>().Single());
        Text("3");
        _terminals[other].Sent.Should().Be("3");
    }

    [AvaloniaFact]
    public void WhenTheGroupIsUngrouped_TheRestOfTheTypingGoesNowhere()
    {
        var a = Open("a", "prod");
        var b = Open("b", "prod");
        Toggle();
        TypeInAll();

        _vm.Groups.Ungroup(a.Group!);
        Settle();
        Text("1");

        _vm.Multiview.IsLive.Should().BeFalse();
        _terminals[a].Sent.Should().BeEmpty();
        _terminals[b].Sent.Should().BeEmpty();
    }
}

public sealed class TileGridTests
{
    [Theory]
    [InlineData(1, 1200, 800, 1, 1200, 800)]
    [InlineData(2, 1200, 800, 2, 600, 800)]
    [InlineData(3, 1200, 800, 2, 600, 400)]
    [InlineData(5, 1200, 800, 3, 400, 400)]
    [InlineData(2, 500, 800, 1, 500, 400)] // too narrow for two side by side
    [InlineData(20, 1200, 800, 3, 400, 180)] // taller than there is room for, so it scrolls
    public void Tiles_AreEqual_AndNeverTooSmall(int count, double width, double height, int columns, double tileWidth, double tileHeight) =>
        TileGrid.Fit(count, width, height).Should().Be((columns, new Size(tileWidth, tileHeight)));
}
