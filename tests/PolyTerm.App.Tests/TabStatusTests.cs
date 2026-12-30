using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Terminal;
using Tmds.DBus.Protocol;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The icon that shows what a tab's program is doing (issue #869), on tabs no surface has shown.</summary>
public sealed class TabStatusTests : IAsyncDisposable
{
    private sealed class Terminal : ITerminalChannel
    {
        public List<string> Sent { get; } = [];
        public event EventHandler<ReadOnlyMemory<byte>>? OutputReceived;
        public string TerminalType => "xterm-256color";
        public ValueTask SendInputAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            lock (Sent) Sent.Add(Encoding.ASCII.GetString(data.Span));
            return ValueTask.CompletedTask;
        }
        public ValueTask ResizeAsync(int cols, int rows, CancellationToken ct = default) => ValueTask.CompletedTask;
        public void Report(string body) => OutputReceived?.Invoke(this, Encoding.UTF8.GetBytes($"\u001b]7501;{body}\a"));
    }

    private sealed class Session(Terminal terminal) : IProtocolSession
    {
        public Guid SessionId { get; } = Guid.NewGuid();
        public ConnectionProfile Profile { get; } = new() { Name = "web-1", ProtocolId = "ssh" };
        public SessionState State { get; private set; } = SessionState.Connected;
        public event EventHandler<SessionStateChangedEventArgs>? StateChanged;
#pragma warning disable CS0067
        public event EventHandler<SessionErrorEventArgs>? ErrorOccurred;
#pragma warning restore CS0067
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ITerminalChannel? Terminal { get; set; } = terminal;
        public IFileTransferChannel? FileTransfer => null;
        public IFramebufferChannel? Framebuffer => null;
        public ITunnelManager? Tunnels => null;
        public INativeHostChannel? NativeHost => null;
        public IWebChannel? Web => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Change(SessionState to)
        {
            var from = State;
            State = to;
            StateChanged?.Invoke(this, new SessionStateChangedEventArgs { Previous = from, Current = to });
        }
    }

    private readonly Terminal _terminal = new();
    private readonly Session _session;
    private readonly SessionTabViewModel _tab;
    private bool _lookedAt;

    // Not the setting of the computer the tests run on.
    private readonly Func<bool> _realAnimationsAreOff = TabStatusIcon.AnimationsAreOff;
    private bool _animationsOff;

    public TabStatusTests()
    {
        TabStatusIcon.AnimationsAreOff = () => _animationsOff;
        _session = new Session(_terminal);
        _tab = new SessionTabViewModel(_session) { OnIsLookedAt = _ => _lookedAt };
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync()
    {
        TabStatusIcon.AnimationsAreOff = _realAnimationsAreOff;
        _tab.Dispose();
        await _session.DisposeAsync();
    }

    private ProgramState Report(string body)
    {
        _terminal.Report(body);
        Dispatcher.UIThread.RunJobs();
        return _tab.Status.Shown;
    }

    [AvaloniaFact]
    public async Task ATabThatWasNeverShown_AnswersTheProgramsQuestion()
    {
        _terminal.Report("?");
        for (var i = 0; i < 100 && _terminal.Sent.Count == 0; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        _terminal.Sent.Should().Equal("\u001b]7501;?\u001b\\");
        _tab.Status.HasStatus.Should().BeFalse("asking isn't reporting");
    }

    [AvaloniaFact]
    public void AResult_StaysUntilTheTabIsLookedAt()
    {
        Report("state=done").Should().Be(ProgramState.Done);
        _tab.Status.MarkSeen();
        _tab.Status.Shown.Should().Be(ProgramState.Idle);
        _tab.Status.HasStatus.Should().BeTrue("the tab keeps its width");

        Report("state=error").Should().Be(ProgramState.Error);
        _lookedAt = true;
        Report("state=done").Should().Be(ProgramState.Idle, "the user was looking when it finished");
        Report("state=blocked").Should().Be(ProgramState.Blocked, "looking doesn't answer the question");
    }

    [AvaloniaFact]
    public void WorkStartingAgain_NeverShowsTheOldResult()
    {
        Report("state=done");
        _tab.Status.MarkSeen();
        var shown = new List<ProgramState>();
        _tab.Status.PropertyChanged += (_, _) => shown.Add(_tab.Status.Shown);
        Report("state=working");
        shown.Should().Equal(ProgramState.Working);
    }

    [AvaloniaFact]
    public void NameAndTooltip_SayTheState_AndTheMessageIsPlainAndShort()
    {
        _tab.AccessibleName.Should().Be("web-1");
        Report("state=blocked:kind=permission:msg=" + Convert.ToBase64String("Run <b>rm</b>?"u8));
        _tab.AccessibleName.Should().Be("web-1, waiting for your permission");
        _tab.Status.ToolTip.Should().Be("Waiting for your permission: Run <b>rm</b>?");

        Report("state=working:progress=40");
        _tab.Status.ToolTip.Should().Be("Working, 40%");

        Report("state=working:msg=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string('a', 199) + "🍵🍵")));
        _tab.Status.ToolTip.Should().Be("Working: " + new string('a', 199) + "…", "a character isn't cut in half");
    }

    [AvaloniaTheory]
    [InlineData("working", ProgramState.None)]
    [InlineData("blocked", ProgramState.None)]
    [InlineData("done", ProgramState.Done)]
    [InlineData("error", ProgramState.Error)]
    public void WhenTheSessionEnds_OnlyAResultStays(string state, ProgramState after)
    {
        Report("state=" + state);
        _session.Change(SessionState.Closed);
        Dispatcher.UIThread.RunJobs();
        _tab.Status.Shown.Should().Be(after);
    }

    [AvaloniaFact]
    public void AfterReconnecting_ItFollowsTheNewTerminal()
    {
        Report("state=working");
        _session.Change(SessionState.Reconnecting);
        var fresh = new Terminal();
        _session.Terminal = fresh;
        _session.Change(SessionState.Connected);
        Dispatcher.UIThread.RunJobs();
        _tab.Status.HasStatus.Should().BeFalse();

        Report("state=error").Should().Be(ProgramState.None, "the old terminal is gone");
        fresh.Report("state=blocked");
        Dispatcher.UIThread.RunJobs();
        _tab.Status.Shown.Should().Be(ProgramState.Blocked);
    }

    [AvaloniaFact]
    public void ClearStatus_IsInTheTabsMenu_WhileThereIsOne_AndAlsoTakesAResultAway()
    {
        var item = TabHeaderMenu.Build(_tab, new TabGroups([], () => null), _ => { }, _ => { }, _ => { })
            .Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Clear Status"));
        item.IsVisible.Should().BeFalse();

        foreach (var state in new[] { "working", "error" })
        {
            Report("state=" + state);
            _tab.Status.Clear();
            _tab.Status.HasStatus.Should().BeFalse();
            Dispatcher.UIThread.RunJobs();
            _tab.Status.HasStatus.Should().BeFalse("nothing that was waiting brings it back");
        }
        Report("state=blocked").Should().Be(ProgramState.Blocked, "the program can report again");

        Report("state=done");
        _session.Change(SessionState.Closed);
        Dispatcher.UIThread.RunJobs();
        _tab.Status.Clear();
        _tab.Status.HasStatus.Should().BeFalse("a result left by a session that ended goes too");
    }

    [AvaloniaFact]
    public void AClosedTab_StopsFollowing()
    {
        _tab.Dispose();
        Report("state=working").Should().Be(ProgramState.None);
    }

    [AvaloniaFact]
    public void EveryState_HasAnIconOfTheSameSize_AndOnlyWorkingTurns()
    {
        var icon = new TabStatusIcon();
        var window = new Window { Content = new StackPanel { Children = { icon } } };
        window.Show();
        foreach (var state in new[] { ProgramState.Working, ProgramState.Blocked, ProgramState.Done, ProgramState.Error, ProgramState.Idle })
        {
            icon.State = state;
            Dispatcher.UIThread.RunJobs();
            icon.Bounds.Width.Should().Be(TabStatusIcon.IconSize);
            var drawn = icon.GetVisualDescendants().OfType<IconPresenter>().Single();
            drawn.IconId.Should().Be("tab." + state.ToString().ToLowerInvariant());
            drawn.Foreground.Should().NotBeNull();
            TabStatusIcon.IsTurning.Should().Be(state == ProgramState.Working);
        }

        icon.State = ProgramState.Working;
        var before = icon.GetVisualDescendants().OfType<IconPresenter>().Single().RenderTransform!.Value;
        TabStatusIcon.TurnAll();
        icon.GetVisualDescendants().OfType<IconPresenter>().Single().RenderTransform!.Value.Should().NotBe(before);
        window.Close();
        TabStatusIcon.IsTurning.Should().BeFalse("the timer stops with the last icon");
    }

    [AvaloniaFact]
    public void EachAnnouncement_ChangesTheTextOnce_EvenTheSameWordsAgain()
    {
        var vm = ActionTestHost.MakeViewModel();
        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(vm.StatusAnnouncement)) changes++; };
        foreach (var expected in new[] { 1, 2, 3 })
        {
            vm.AnnounceStatus("web-1: finished");
            changes.Should().Be(expected);
            vm.StatusAnnouncement.Trim().Should().Be("web-1: finished");
        }
    }

    [AvaloniaFact]
    public void WithAnimationsOff_TheWorkingIconStandsStillUpright_AndFollowsAChange()
    {
        var icon = new TabStatusIcon { State = ProgramState.Working };
        var window = new Window { Content = icon };
        window.Show();
        double Angle() => ((Avalonia.Media.RotateTransform)icon.GetVisualDescendants().OfType<IconPresenter>().Single().RenderTransform!).Angle;
        TabStatusIcon.TurnAll();
        TabStatusIcon.TurnAll();
        Angle().Should().NotBe(0);

        _animationsOff = true;
        TabStatusIcon.TurnAll();
        Angle().Should().Be(0);
        TabStatusIcon.TurnAll();
        Angle().Should().Be(0);

        _animationsOff = false;
        TabStatusIcon.TurnAll();
        Angle().Should().NotBe(0);
        window.Close();
    }

    [Fact]
    public void ThePortalsSettings_AreRead_AlsoWrappedTwice()
    {
        const string gnome = "org.gnome.desktop.interface", shared = "org.freedesktop.appearance";
        SystemAnimations.SaysOff(gnome, "enable-animations", false).Should().BeTrue();
        SystemAnimations.SaysOff(gnome, "enable-animations", VariantValue.Variant(true)).Should().BeFalse();
        SystemAnimations.SaysOff(shared, "reduced-motion", VariantValue.Variant(1u)).Should().BeTrue();
        SystemAnimations.SaysOff(shared, "reduced-motion", 0u).Should().BeFalse();
        SystemAnimations.SaysOff(shared, "reduced-motion", 7u).Should().BeFalse("unknown values mean no preference");
        SystemAnimations.SaysOff(shared, "color-scheme", 1u).Should().BeNull();
        SystemAnimations.SaysOff(gnome, "enable-animations", "no").Should().BeNull("it isn't of the documented type");
    }

    [AvaloniaFact]
    public async Task ScreenReaders_AreToldOnce_WhenAStateLasts()
    {
        var said = new List<string>();
        var announcer = new TabStatusAnnouncer(said.Add, settle: TimeSpan.FromMilliseconds(100), gap: TimeSpan.FromMilliseconds(600));
        _tab.Status.PropertyChanged += (_, _) => announcer.Changed(_tab);
        Task Wait(int ms) => Task.Delay(ms, TestContext.Current.CancellationToken);

        for (var i = 0; i < 20; i++) { Report("state=done"); Report("state=working"); }
        await Wait(250);
        said.Should().BeEmpty("no state lasted");

        Report("state=blocked:kind=question");
        await Wait(300);
        said.Should().Equal("web-1: waiting for your answer");

        Report("state=working");
        Report("state=done");
        await Wait(150);
        said.Should().HaveCount(1, "one tab doesn't speak again so soon");
        await Wait(700);
        said.Should().Equal("web-1: waiting for your answer", "web-1: finished");

        _lookedAt = true;
        Report("state=blocked");
        await Wait(900);
        said.Should().HaveCount(2, "the user is looking at it");
    }
}
