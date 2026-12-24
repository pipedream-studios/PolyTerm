using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Macros;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Broadcasting to one tab group (issue #725). These run on the real <see cref="SessionManager"/>, down to the bytes each
/// session's terminal gets, because the point is that a session outside the target gets none.
/// </summary>
public sealed class BroadcastTargetTests
{
    private sealed class RecordingTerminal : ITerminalChannel
    {
        public StringBuilder Got { get; } = new();
#pragma warning disable CS0067
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
#pragma warning restore CS0067
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            Got.Append(Encoding.UTF8.GetString(data.Span));
            return ValueTask.CompletedTask;
        }
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class FakeSession(SessionContext context, bool hasTerminal) : IProtocolSession
    {
        public Guid SessionId => context.SessionId;
        public ConnectionProfile Profile => context.Profile;
        public SessionState State { get; private set; }
        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
#pragma warning disable CS0067
        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;
#pragma warning restore CS0067
        public RecordingTerminal Received { get; } = new();
        public ITerminalChannel? Terminal => hasTerminal ? Received : null;
        public IFramebufferChannel? Framebuffer { get; } = hasTerminal ? null : Mock.Of<IFramebufferChannel>();
        public IFileTransferChannel? FileTransfer => null;
        public ITunnelManager? Tunnels => null;
        public INativeHostChannel? NativeHost => null;
        public IWebChannel? Web => null;

        public void Become(SessionState state)
        {
            var previous = State;
            State = state;
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = previous, Current = state });
            Dispatcher.UIThread.RunJobs();
        }

        public Task ConnectAsync(CancellationToken ct = default) { State = SessionState.Connected; return Task.CompletedTask; }
        public Task DisconnectAsync(CancellationToken ct = default) { Become(SessionState.Closed); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A main view model on a real session manager, with a tab for each connection opened.</summary>
    private sealed class Rig
    {
        private readonly Dictionary<string, FakeSession> _sessions = [];
        private readonly SessionManager _manager;

        public MainViewModel Vm { get; }

        public Rig(string names)
        {
            var registry = new Mock<IProtocolRegistry>();
            Protocol("ssh", ProtocolCapabilities.Terminal | ProtocolCapabilities.InputBroadcast, terminal: true);
            Protocol("serial", ProtocolCapabilities.Terminal, terminal: true);
            Protocol("rdp", ProtocolCapabilities.None, terminal: false);

            var store = new Mock<IProfileStore>();
            store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
            _manager = new SessionManager(registry.Object, store.Object, [], Mock.Of<IHostKeyPolicy>(), NullLogger<SessionManager>.Instance);
            var ports = Mock.Of<IComPortWatcher>(w => w.CurrentPorts == Array.Empty<PolyTerm.Protocols.Serial.DetectedComPort>());
            Vm = new MainViewModel(_manager, new ConnectionTreeViewModel(store.Object, _manager, registry.Object, ports));
            foreach (var name in names.Split(' ')) Open(name);

            void Protocol(string id, ProtocolCapabilities capabilities, bool terminal)
            {
                var descriptor = new Mock<IProtocolDescriptor>();
                descriptor.Setup(d => d.Capabilities).Returns(capabilities);
                descriptor.Setup(d => d.CreateSession(It.IsAny<SessionContext>()))
                    .Returns((SessionContext c) => _sessions[c.Profile.Name] = new FakeSession(c, terminal));
                registry.Setup(r => r.Find(id)).Returns(descriptor.Object);
            }
        }

        /// <summary>Opens a session whose protocol is the name's first part ("serial-1"), or SSH.</summary>
        public void Open(string name)
        {
            var protocol = name.Split('-')[0] is "serial" or "rdp" ? name.Split('-')[0] : "ssh";
            var profile = new ConnectionProfile { Name = name, ProtocolId = protocol };
            profile.Settings["onClose"] = System.Text.Json.JsonSerializer.SerializeToElement("Close");
            _manager.OpenDirectAsync(profile).IsCompletedSuccessfully.Should().BeTrue();
            Dispatcher.UIThread.RunJobs();
        }

        public FakeSession Session(string name) => _sessions[name];
        public SessionTabViewModel Tab(string name) => Vm.Tabs.First(t => t.Profile.Name == name);

        public TabGroup Group(string group, string names)
        {
            foreach (var name in names.Split(' ')) Vm.Groups.SetGroup(Tab(name), Vm.Groups.GetOrCreate(group));
            return Vm.Groups.Find(group)!;
        }

        public void Close(string name) { Vm.CloseTabCommand.Execute(Tab(name)); Dispatcher.UIThread.RunJobs(); }

        public void TurnOn(string activeTab) { Vm.ActiveTab = Tab(activeTab); Vm.BroadcastEnabled = true; }

        public void Pick(string? group) =>
            Vm.BroadcastTarget.Selected = Vm.BroadcastTarget.Choices.Single(c => c.Group?.Name == group);

        /// <summary>Sends from the bar, checks that <see cref="BroadcastTarget.Count"/> told the truth, and says who got it.</summary>
        public string SendReaches()
        {
            foreach (var session in _sessions.Values) session.Received.Got.Clear();
            var promised = Vm.BroadcastTarget.Count;
            Vm.BroadcastText = "id";
            Vm.SendBroadcastTextCommand.Execute(null);

            var got = _sessions.Where(s => s.Value.Received.Got.Length > 0).ToList();
            got.Should().OnlyContain(s => s.Value.Received.Got.ToString() == "id\r");
            got.Should().HaveCount(promised, "the bar says how many sessions it reaches");
            return string.Join(" ", got.Select(s => s.Key).Order());
        }
    }

    // ─── Who gets it ───────────────────────────────────────────────────────

    [AvaloniaFact]
    public void AGroup_GetsTheText_AndNoSessionOutsideItDoes()
    {
        var rig = new Rig("a b c d serial-1 rdp-1");
        rig.Group("prod", "a c serial-1 rdp-1");
        rig.Group("staging", "d");

        rig.TurnOn("a");

        rig.SendReaches().Should().Be("a c", "serial and remote desktop sessions in the group don't take broadcasts");
        rig.Vm.BroadcastText.Should().BeEmpty();
        rig.Pick("staging");
        rig.SendReaches().Should().Be("d");
        rig.Pick(null);
        rig.SendReaches().Should().Be("a b c d");
    }

    [AvaloniaFact]
    public void TurningItOn_StartsWithTheActiveTabsGroup_OrEveryTerminal()
    {
        var rig = new Rig("a b");
        var prod = rig.Group("prod", "a");

        rig.TurnOn("a");
        rig.Vm.BroadcastTarget.Selected!.Group.Should().BeSameAs(prod);
        rig.Vm.BroadcastEnabled = false;
        rig.Vm.BroadcastTarget.Selected.Should().BeNull();
        rig.Vm.BroadcastTarget.Sessions().Should().BeEmpty("off means nobody");

        rig.TurnOn("b");
        rig.Vm.BroadcastTarget.Selected!.Group.Should().BeNull();
        rig.SendReaches().Should().Be("a b");
    }

    [AvaloniaFact]
    public void SwitchingOpeningAndClosingTabs_KeepsTheTarget()
    {
        var rig = new Rig("a b c d");
        var prod = rig.Group("prod", "a b");
        rig.Group("staging", "d");
        rig.TurnOn("a");

        rig.Vm.ActiveTab = rig.Tab("d");
        rig.SendReaches().Should().Be("a b");
        rig.Open("e");
        rig.Close("c");
        rig.Close("d");
        rig.SendReaches().Should().Be("a b");
        rig.Close("a");
        rig.SendReaches().Should().Be("b");
        rig.Vm.BroadcastTarget.Selected!.Group.Should().BeSameAs(prod);
    }

    [AvaloniaFact]
    public void TabsJoiningAndLeavingTheGroup_CountStraightAway()
    {
        var rig = new Rig("a b c");
        var prod = rig.Group("prod", "a b");
        rig.TurnOn("a");

        rig.Vm.Groups.SetGroup(rig.Tab("c"), prod);
        rig.SendReaches().Should().Be("a b c");
        rig.Vm.Groups.SetGroup(rig.Tab("a"), null);
        rig.SendReaches().Should().Be("b c");
    }

    [AvaloniaFact]
    public void ASessionThatEndsOrIsReconnecting_DoesNotCount()
    {
        var rig = new Rig("a b c");
        rig.Vm.KeepEndedTabsOpen = true;
        rig.Group("prod", "a b");
        rig.TurnOn("a");

        rig.Session("a").Become(SessionState.Reconnecting);
        rig.SendReaches().Should().Be("b");
        rig.Session("a").Become(SessionState.Connected);
        rig.SendReaches().Should().Be("a b");

        rig.Session("b").Become(SessionState.Faulted);
        rig.Tab("b").IsEnded.Should().BeTrue("its tab stays, in the group");
        rig.SendReaches().Should().Be("a");
    }

    [AvaloniaFact]
    public void WithNoSessionToSendTo_NothingIsSent_AndTheTextStays()
    {
        var rig = new Rig("a serial-1");
        rig.Group("consoles", "serial-1");
        rig.TurnOn("serial-1");

        rig.SendReaches().Should().BeEmpty();

        rig.Vm.BroadcastTarget.CountText.Should().Be("No sessions");
        rig.Vm.BroadcastText.Should().Be("id");
        rig.Vm.BroadcastEnabled.Should().BeTrue();
    }

    // ─── The group goes ────────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData("close")]
    [InlineData("ungroup")]
    [InlineData("remove")]
    [InlineData("merge")]
    public void WhenTheTargetGroupGoes_BroadcastTurnsOff_AndNothingMoreIsSent(string how)
    {
        var rig = new Rig("a b c");
        var prod = rig.Group("prod", "a");
        rig.Group("staging", "b");
        rig.TurnOn("a");
        rig.Vm.BroadcastText = "half-typed";

        if (how == "close") rig.Close("a");
        else if (how == "ungroup") rig.Vm.Groups.Ungroup(prod);
        else if (how == "remove") rig.Vm.Groups.SetGroup(rig.Tab("a"), null);
        else rig.Vm.Groups.Rename(prod, "Staging");

        rig.Vm.BroadcastEnabled.Should().BeFalse();
        rig.Vm.StatusNotice.Should().Be("Broadcast turned off: group prod is no longer open");
        rig.Vm.BroadcastText.Should().BeEmpty("it was meant for that group, not for whatever is picked next");
        rig.Vm.BroadcastTarget.Choices.Should().NotContain(c => c.Group == prod);
        rig.SendReaches().Should().BeEmpty();
        rig.Vm.BroadcastCommand.Execute("reboot\r");
        foreach (var name in new[] { "a", "b", "c" }) rig.Session(name).Received.Got.Length.Should().Be(0);
    }

    [AvaloniaFact]
    public void AnotherGroupGoing_ChangesNothing()
    {
        var rig = new Rig("a b");
        rig.Group("prod", "a");
        rig.Group("staging", "b");
        rig.TurnOn("a");

        rig.Vm.Groups.Ungroup(rig.Vm.Groups.Find("staging")!);

        rig.Vm.BroadcastEnabled.Should().BeTrue();
        rig.SendReaches().Should().Be("a");
    }

    [AvaloniaFact]
    public void RenamingTheTargetGroup_KeepsIt_AndUpdatesTheHint()
    {
        var rig = new Rig("a b");
        var prod = rig.Group("prod", "a");
        rig.TurnOn("a");
        rig.Vm.BroadcastTarget.Hint.Should().Be("Type to broadcast to group prod…");
        var changed = new List<string?>();
        rig.Vm.BroadcastTarget.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        rig.Vm.Groups.Rename(prod, "live");

        rig.Vm.BroadcastTarget.Hint.Should().Be("Type to broadcast to group live…");
        changed.Should().Contain(nameof(BroadcastTarget.Hint));
        rig.SendReaches().Should().Be("a");
    }

    /// <summary>A long random mix of changes. After each, a send must reach exactly the target's live sessions.</summary>
    [AvaloniaFact]
    public void WhateverHappens_InputOnlyReachesTheTarget()
    {
        var rig = new Rig("a b c d e f g h");
        var random = new Random(725);
        var names = "a b c d e f g h".Split(' ').ToList();
        for (var step = 0; step < 400; step++)
        {
            var name = names[random.Next(names.Count)];
            var wasOn = rig.Vm.BroadcastTarget.Selected;
            switch (random.Next(8))
            {
                case 0: rig.Vm.Groups.SetGroup(rig.Tab(name), rig.Vm.Groups.GetOrCreate($"g{random.Next(3)}")); break;
                case 1: rig.Vm.Groups.SetGroup(rig.Tab(name), null); break;
                case 2 when rig.Tab(name).Group is { } g: rig.Vm.Groups.Ungroup(g); break;
                case 3 when rig.Tab(name).Group is { } g: rig.Vm.Groups.Rename(g, $"g{random.Next(3)}"); break;
                case 4: rig.Vm.ActiveTab = rig.Tab(name); break;
                case 5 when names.Count > 4: rig.Close(name); names.Remove(name); break;
                case 6: names.Add($"n{step}"); rig.Open($"n{step}"); break;
                case 7: rig.Session(name).Become(rig.Session(name).State == SessionState.Connected ? SessionState.Reconnecting : SessionState.Connected); break;
            }
            // By itself the target only ever stays, or goes.
            rig.Vm.BroadcastTarget.Selected.Should().Match<BroadcastChoice?>(now => now == wasOn || now == null);
            rig.Vm.BroadcastEnabled.Should().Be(rig.Vm.BroadcastTarget.Selected is not null);

            var target = rig.Vm.BroadcastTarget.Selected;
            var expected = names.Where(n => target is not null && (target.Group is null || rig.Tab(n).Group == target.Group)
                                            && rig.Session(n).State == SessionState.Connected).Order();
            rig.SendReaches().Should().Be(string.Join(" ", expected), $"step {step}");
            if (random.Next(4) == 0) rig.Vm.BroadcastEnabled = !rig.Vm.BroadcastEnabled;
        }
    }

    // ─── Macros ────────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void Macros_GoToTheTarget_AndCanRunOnlyWhenItHasASession()
    {
        var rig = new Rig("a b serial-1");
        rig.Group("prod", "a");
        rig.Group("consoles", "serial-1");
        var macro = new MacroDefinition { Id = Guid.NewGuid(), Name = "uptime", Body = "uptime" };
        using var host = new ActionTestHost();
        var registry = new ActionRegistry(rig.Vm, host.Handlers with { GetMacros = () => [macro] });
        var button = registry.Bind("action.macros.run", macro.Id.ToString("D"))!;

        rig.TurnOn("a");
        rig.Vm.ActiveTab = rig.Tab("b");
        button.IsEnabled.Should().BeTrue();
        rig.Vm.BroadcastCommand.Execute("uptime\r"); // What the macros window, the toolbar and the palette all call.
        rig.Session("a").Received.Got.ToString().Should().Be("uptime\r");
        rig.Session("b").Received.Got.Length.Should().Be(0);

        rig.Pick("consoles");
        button.IsEnabled.Should().BeFalse("the active tab is a terminal, but a macro would go to the target");
        rig.Vm.BroadcastEnabled = false;
        button.IsEnabled.Should().BeTrue("now it goes to the active tab");
        registry.Detach();
    }

    // ─── The picker ────────────────────────────────────────────────────────

    private static (Window Window, BroadcastBar Bar, ComboBox Picker) ShowBar(Rig rig)
    {
        ThemeTestHost.FluentApp();
        var bar = new BroadcastBar { DataContext = rig.Vm };
        bar.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(MainViewModel.BroadcastEnabled)));
        var elsewhere = new TextBox { Name = "Elsewhere" };
        var window = new Window { Width = 800, Height = 200, Content = new StackPanel { Children = { elsewhere, bar } } };
        window.Show();
        window.UpdateLayout();
        return (window, bar, bar.FindControl<ComboBox>("TargetPicker")!);
    }

    private static void Press(Window window, PhysicalKey key)
    {
        window.KeyPressQwerty(key, RawInputModifiers.None);
        window.KeyReleaseQwerty(key, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void ThePicker_ShowsTheTarget_AndTheArrowKeysChangeIt()
    {
        var rig = new Rig("a b c");
        rig.Group("prod", "a");
        rig.TurnOn("c");
        var (window, bar, picker) = ShowBar(rig);
        picker.SelectedIndex.Should().Be(0);
        AutomationProperties.GetName(picker).Should().Be("Broadcast to");

        picker.Focus();
        Press(window, PhysicalKey.ArrowDown);

        rig.Vm.BroadcastTarget.Selected!.Group!.Name.Should().Be("prod");
        bar.FindControl<TextBlock>("TargetCount")!.Text.Should().Be("1 session");
        bar.FindControl<TextBox>("BroadcastInput")!.PlaceholderText.Should().Be("Type to broadcast to group prod…");
        rig.SendReaches().Should().Be("a");

        // Neither typing with the picker focused nor the wheel over it may change where commands go.
        window.KeyTextInput("a");
        window.MouseWheel(picker.TranslatePoint(new Point(20, 10), window)!.Value, new Vector(0, 1));
        Dispatcher.UIThread.RunJobs();
        rig.Vm.BroadcastTarget.Selected!.Group!.Name.Should().Be("prod");
        window.Close();
    }

    [AvaloniaFact]
    public void ThePickersList_HasEachOpenGroup_WithItsNameForScreenReadersAndItsColour()
    {
        var rig = new Rig("a b");
        rig.Group("prod", "a").Color = "Red";
        rig.TurnOn("a");
        var (window, _, picker) = ShowBar(rig);

        picker.IsDropDownOpen = true;
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();

        ControlAutomationPeer.CreatePeerForElement(picker).GetProvider<IValueProvider>()?.Value.Should().Be("Group prod");
        var items = Enumerable.Range(0, 2).Select(picker.ContainerFromIndex).Cast<ComboBoxItem>().ToList();
        items.Select(AutomationProperties.GetName).Should().Equal("All terminals", "Group prod");
        items[1].GetVisualDescendants().OfType<Border>().Should().Contain(b => ThemeResource.GetBackgroundKey(b) == "PolyTerm.TabColor.Red");
        picker.IsDropDownOpen = false;
        window.Close();
    }

    [AvaloniaFact]
    public void ThePicker_KeepsItsSelection_AsOtherGroupsComeAndGo()
    {
        var rig = new Rig("a b c");
        rig.Vm.Groups.GetOrCreate("early"); // Made first, so it goes in the list before prod once it has a tab.
        rig.Group("prod", "b");
        rig.TurnOn("b");
        var (window, _, picker) = ShowBar(rig);

        rig.Group("early", "a");
        rig.Group("late", "c");
        Dispatcher.UIThread.RunJobs();
        rig.Vm.BroadcastTarget.Choices.Select(c => c.Group?.Name).Should().Equal(null, "early", "prod", "late");
        picker.SelectedItem.Should().Be(rig.Vm.BroadcastTarget.Selected);
        rig.SendReaches().Should().Be("b");

        rig.Vm.Groups.Ungroup(rig.Vm.Groups.Find("early")!);
        Dispatcher.UIThread.RunJobs();
        picker.SelectedItem.Should().Be(rig.Vm.BroadcastTarget.Selected);
        rig.SendReaches().Should().Be("b");
        window.Close();
    }

    /// <summary>
    /// The group's name and the broadcast bar go in the same layout pass, and the first tab kept the name's width
    /// (see <see cref="TabStripPanel"/>). A tab's title changing as the bar goes did the same without any groups.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("ungroup")]
    [InlineData("leave")]
    [InlineData("rename tab")]
    public void WhenTheBarGoes_AsATabChangesWidth_TheTabsArePlacedAgain(string how)
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b c");
        var window = new MainWindow { Width = 1200, Height = 500, OpenSessions = () => 0 };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        window.Show();
        window.GetVisualDescendants().OfType<BroadcastBar>().Single().DataContext = rig.Vm;
        try
        {
            var prod = rig.Group("prod", how == "leave" ? "a" : "a b");
            rig.TurnOn("b");
            rig.Pick("prod");
            Dispatcher.UIThread.RunJobs();
            var before = Item("a").Bounds.Width;

            if (how == "ungroup") rig.Vm.Groups.Ungroup(prod);
            else if (how == "leave") rig.Vm.Groups.SetGroup(rig.Tab("a"), null);
            else
            {
                rig.Tab("a").CustomTitle = "a much longer name";
                rig.Vm.BroadcastEnabled = false;
            }
            Dispatcher.UIThread.RunJobs();

            Item("a").Bounds.Width.Should().NotBe(before).And.Be(Item("a").DesiredSize.Width);
            Item("b").Bounds.X.Should().Be(Item("a").Bounds.Right);
        }
        finally
        {
            window.Close();
        }

        TabItem Item(string name) => window.GetVisualDescendants().OfType<TabItem>().Single(i => i.DataContext == rig.Tab(name));
    }

    [AvaloniaFact]
    public void WhenTheTargetGroupGoes_WhileTyping_TheRestOfTheTypingGoesNowhere()
    {
        var rig = new Rig("a b");
        var prod = rig.Group("prod", "a");
        rig.TurnOn("a");
        var (window, bar, _) = ShowBar(rig);
        bar.FindControl<TextBox>("BroadcastInput")!.Focus();
        window.KeyTextInput("rebo");

        rig.Vm.Groups.Ungroup(prod);
        Dispatcher.UIThread.RunJobs();
        window.KeyTextInput("ot");
        Press(window, PhysicalKey.Enter);

        rig.Session("a").Received.Got.Length.Should().Be(0);
        rig.Session("b").Received.Got.Length.Should().Be(0);
        ((StackPanel)window.Content!).Children.OfType<TextBox>().Single().Text.Should().BeNullOrEmpty("focus doesn't jump elsewhere");

        rig.Vm.BroadcastEnabled = true;
        Dispatcher.UIThread.RunJobs();
        rig.Vm.BroadcastText.Should().BeNullOrEmpty();
        window.Close();
    }

    // ─── Who has the keyboard when a tab closes ────────────────────────────

    /// <summary>The real window with the broadcast box focused, a1 and a2 in the target group and b1 in another.</summary>
    private static (Rig Rig, MainWindow Window, BroadcastBar Bar) Typing(string activeTab)
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a1 a2 b1");
        rig.Group("prod", "a1 a2");
        rig.Group("dr", "b1");
        var window = new MainWindow { Width = 1200, Height = 500, OpenSessions = () => 0 };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        var bar = window.FindControl<BroadcastBar>("Broadcast")!;
        bar.DataContext = rig.Vm;
        window.Show();
        rig.TurnOn("a1");
        rig.Vm.ActiveTab = rig.Tab(activeTab);
        Settle(window);
        bar.FindControl<TextBox>("BroadcastInput")!.Focus();
        window.KeyTextInput("rebo");
        rig.Vm.BroadcastText.Should().Be("rebo");
        return (rig, window, bar);
    }

    /// <summary>Lays out and runs what was posted, more than once, as a new surface asks for the focus after it loads.</summary>
    private static void Settle(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void TypeTheRest(Window window)
    {
        window.KeyTextInput("ot");
        Press(window, PhysicalKey.Tab);
        Press(window, PhysicalKey.Space);
        Press(window, PhysicalKey.Enter);
        Settle(window);
    }

    private static TerminalSurface Terminal(Window window) =>
        window.GetVisualDescendants().OfType<TerminalSurface>().Single(t => t.IsEffectivelyVisible);

    private static void NobodyGotAnything(Rig rig) =>
        (rig.Session("a1").Received.Got.Length + rig.Session("a2").Received.Got.Length + rig.Session("b1").Received.Got.Length)
            .Should().Be(0);

    [AvaloniaTheory]
    [InlineData("b1", "exit")] // The active tab isn't in the group.
    [InlineData("a1", "exit")]
    [InlineData("a2", "exit")]
    [InlineData("b1", "ungroup")]
    [InlineData("a1", "ungroup")]
    [InlineData("a1", "close all")]
    [InlineData("a1", "merge")]
    public void WhenTheTargetGoes_WhileTyping_NoSessionGetsTheRest_UntilTheUserClicks(string activeTab, string how)
    {
        var (rig, window, _) = Typing(activeTab);
        try
        {
            var prod = rig.Vm.Groups.Find("prod")!;
            if (how == "ungroup") rig.Vm.Groups.Ungroup(prod);
            else if (how == "merge")
                foreach (var name in new[] { "a1", "a2" }) rig.Vm.Groups.SetGroup(rig.Tab(name), rig.Vm.Groups.Find("dr"));
            else
                foreach (var name in new[] { "a1", "a2" })
                {
                    if (how == "exit") rig.Session(name).Become(SessionState.Closed);
                    else rig.Close(name);
                    Settle(window);
                }
            Settle(window);
            rig.Vm.BroadcastEnabled.Should().BeFalse();

            TypeTheRest(window);
            NobodyGotAnything(rig);
            window.FocusManager!.GetFocusedElement().Should().Match(e => e == null || e == window, "nothing may be pressed either");

            // Escape gives Tab back, for anyone without a mouse, and a click gives the keyboard back.
            Press(window, PhysicalKey.Escape);
            Press(window, PhysicalKey.Tab);
            window.FocusManager.GetFocusedElement().Should().NotBeNull().And.NotBe(window);
            window.MouseDown(Terminal(window).TranslatePoint(new Point(50, 50), window)!.Value, MouseButton.Left);
            window.MouseUp(Terminal(window).TranslatePoint(new Point(50, 50), window)!.Value, MouseButton.Left);
            window.KeyTextInput("x");
            Settle(window);
            rig.Session(rig.Vm.ActiveTab!.Profile.Name).Received.Got.ToString().Should().Be("x");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTheory]
    [InlineData("b1")]
    [InlineData("a1")]
    public void UngroupingFromTheMenu_WhileTyping_LeavesNobodyWithTheKeyboard(string activeTab)
    {
        var (rig, window, bar) = Typing(activeTab);
        try
        {
            var name = window.GetVisualDescendants().OfType<TabGroupChip>().First(c => c.IsEffectivelyVisible);
            var at = name.TranslatePoint(new Point(4, 4), window)!.Value;
            window.MouseDown(at, MouseButton.Right);
            window.MouseUp(at, MouseButton.Right);
            Settle(window);
            name.ContextMenu!.IsOpen.Should().BeTrue();
            var ungroup = name.ContextMenu.GetLogicalDescendants().OfType<MenuItem>().Single(i => i.Header is "Ungroup");
            ungroup.Focus();
            ungroup.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter, Source = ungroup });
            Settle(window);
            rig.Vm.BroadcastEnabled.Should().BeFalse();
            bar.IsVisible.Should().BeFalse();

            rig.Session("a1").Become(SessionState.Closed); // The strip changes again, with nobody having clicked.
            TypeTheRest(window);

            NobodyGotAnything(rig);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WhenTheTargetGoes_WhileTyping_ARemoteDesktopDoesntTakeTheFocusEither()
    {
        var (rig, window, _) = Typing("a1");
        try
        {
            rig.Open("rdp-1"); // Closing the active tab shows the last one.
            foreach (var name in new[] { "a1", "a2" }) rig.Session(name).Become(SessionState.Closed);
            rig.Vm.ActiveTab = rig.Tab("rdp-1");
            Settle(window);

            window.GetVisualDescendants().OfType<FramebufferSurface>().Single().IsFocused.Should().BeFalse();
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void WhenOneTargetTabCloses_WhileTyping_TheRestStillGoesToTheOthers()
    {
        var (rig, window, bar) = Typing("b1");
        try
        {
            rig.Session("a1").Become(SessionState.Closed);
            Settle(window);
            bar.FindControl<TextBox>("BroadcastInput")!.IsFocused.Should().BeTrue();

            window.KeyTextInput("ot");
            Press(window, PhysicalKey.Enter);

            rig.Session("a2").Received.Got.ToString().Should().Be("reboot\r");
            rig.Session("b1").Received.Got.Length.Should().Be(0);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// On X11 a web page gets the keys while the mouse is over it, whatever has the focus, so it must know when to let them
    /// through. What the page's own window does with that is only visible on a real desktop.
    /// </summary>
    [AvaloniaFact]
    public void AWebPage_KnowsWhenTheKeyboardIsNotForIt_AndGetsItBackWhenClicked()
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b");
        var prod = rig.Group("prod", "a");
        rig.TurnOn("a");
        var bar = new BroadcastBar { DataContext = rig.Vm };
        bar.Bind(Visual.IsVisibleProperty, new Avalonia.Data.Binding(nameof(MainViewModel.BroadcastEnabled)));
        var page = new WebSurface { Height = 100, Margin = new Thickness(0, 120, 0, 0) };
        var window = new Window { Width = 800, Height = 300, Content = new StackPanel { Children = { page, bar } } };
        window.Show();
        Settle(window);
        SurfaceFocus.GetHeldBack(page).Should().BeFalse();

        bar.FindControl<TextBox>("BroadcastInput")!.Focus();
        SurfaceFocus.GetHeldBack(page).Should().BeTrue("the text is for the broadcast");
        rig.Vm.Groups.Ungroup(prod);
        Settle(window);
        SurfaceFocus.GetHeldBack(page).Should().BeTrue("the user may still be typing");

        window.MouseDown(new Point(50, 210), MouseButton.Left);
        window.MouseUp(new Point(50, 210), MouseButton.Left);
        SurfaceFocus.GetHeldBack(page).Should().BeFalse();
        page.IsKeyboardFocusWithin.Should().BeTrue();
        window.Close();
    }

    [AvaloniaTheory]
    [InlineData("the user turned broadcast off")]
    [InlineData("the box didn't have the focus")]
    [InlineData("the user ran a command afterwards")]
    public void OtherwiseATabShown_TakesTheFocusAsUsual(string because)
    {
        var (rig, window, bar) = Typing("a1");
        try
        {
            if (because == "the user turned broadcast off") rig.Vm.BroadcastEnabled = false;
            if (because == "the box didn't have the focus") Terminal(window).Focus();
            foreach (var name in new[] { "a1", "a2" }) rig.Session(name).Become(SessionState.Closed);
            Settle(window);
            if (because == "the user ran a command afterwards")
            {
                bar.UserActed();
                rig.Open("c1");
                rig.Vm.ActiveTab = rig.Tab("c1");
                Settle(window);
            }

            Terminal(window).IsFocused.Should().BeTrue();
        }
        finally
        {
            window.Close();
        }
    }
}
