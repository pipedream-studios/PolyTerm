using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Which tab is active, and which session has the keyboard, after a tab closes (issue #729) or is clicked (issue #730).
/// </summary>
public sealed class ClosingTabsTests
{
    /// <summary>A main view model with a tab for each name. The last one opened is active.</summary>
    private sealed class Rig
    {
        private readonly Mock<ISessionManager> _sessions = new();
        private readonly Dictionary<string, IProtocolSession> _open = [];

        public MainViewModel Vm { get; }

        /// <summary>Every active tab there has been since the last <see cref="Activate"/>.</summary>
        public List<string?> Changes { get; } = [];

        public Rig(string names, string onClose = "Close")
        {
            var store = new Mock<IProfileStore>();
            store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
            var ports = Mock.Of<IComPortWatcher>(w => w.CurrentPorts == Array.Empty<PolyTerm.Protocols.Serial.DetectedComPort>());
            Vm = new MainViewModel(_sessions.Object,
                new ConnectionTreeViewModel(store.Object, _sessions.Object, Mock.Of<IProtocolRegistry>(), ports));
            Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ActiveTab)) Changes.Add(Vm.ActiveTab?.Profile.Name);
            };
            foreach (var name in names.Split(' ')) Open(name, onClose);
        }

        private void Open(string name, string onClose)
        {
            var id = Guid.NewGuid();
            var profile = new ConnectionProfile
            {
                Name = name, ProtocolId = "ssh",
                Settings = { ["onClose"] = JsonSerializer.SerializeToElement(onClose) },
            };
            var terminal = new FakeTerminalChannel();
            var session = Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile
                && s.State == SessionState.Connected && s.Terminal == terminal);
            _open[name] = session;
            _sessions.Setup(s => s.CloseAsync(id, It.IsAny<CancellationToken>())).Returns(() =>
            {
                Raise(session, byRequest: true);
                return Task.CompletedTask;
            });
            _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = session });
            Dispatcher.UIThread.RunJobs();
        }

        private void Raise(IProtocolSession session, bool byRequest) =>
            _sessions.Raise(s => s.SessionClosed += null, _sessions.Object,
                new SessionEventArgs { Session = session, EndedByRequest = byRequest });

        public SessionTabViewModel Tab(string name) => Vm.Tabs.First(t => t.Profile.Name == name);

        public string Got(string name) => ((FakeTerminalChannel)Tab(name).Terminal!).Got.ToString();

        public void Activate(string name)
        {
            Vm.ActiveTab = Tab(name);
            Dispatcher.UIThread.RunJobs();
            Changes.Clear();
        }

        public void EndByItself(string name)
        {
            Raise(_open[name], byRequest: false);
            Dispatcher.UIThread.RunJobs();
        }

        public void Close(string name)
        {
            Vm.CloseTabCommand.Execute(Tab(name));
            Dispatcher.UIThread.RunJobs();
        }
    }

    [AvaloniaTheory]
    [InlineData("Close")]
    [InlineData("Detach")]
    public void ClosingABackgroundTab_LeavesTheActiveOneAlone(string onClose)
    {
        var rig = new Rig("a b c d", onClose);
        rig.Activate("b");

        rig.Close("c");
        rig.Close("a");
        rig.Close("d");

        rig.Vm.ActiveTab.Should().BeSameAs(rig.Tab("b"));
        rig.Changes.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("a", "b", "Close")]
    [InlineData("b", "c", "Close")]
    [InlineData("c", "b", "Close")] // The last tab has none on its right.
    [InlineData("a", "b", "Detach")]
    [InlineData("b", "c", "Detach")]
    [InlineData("c", "b", "Detach")]
    public void ClosingTheActiveTab_GoesToTheOneOnItsRight_OrElseItsLeft(string active, string next, string onClose)
    {
        var rig = new Rig("a b c", onClose);
        rig.Activate(active);

        rig.Close(active);

        rig.Vm.ActiveTab.Should().BeSameAs(rig.Tab(next));
        rig.Changes.Should().Equal(next);
    }

    [AvaloniaTheory]
    [InlineData("Close")]
    [InlineData("Detach")]
    public void ClosingTheOnlyTab_LeavesNoneActive(string onClose)
    {
        var rig = new Rig("a", onClose);

        rig.Close("a");

        rig.Vm.Tabs.Should().BeEmpty();
        rig.Vm.ActiveTab.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task ClosingABackgroundGroup_LeavesTheActiveTabAlone()
    {
        var rig = new Rig("a b c d");
        var prod = rig.Vm.Groups.GetOrCreate("prod");
        rig.Vm.Groups.SetGroup(rig.Tab("b"), prod);
        rig.Vm.Groups.SetGroup(rig.Tab("c"), prod);
        rig.Activate("a");

        await rig.Vm.CloseGroupAsync(prod);
        Dispatcher.UIThread.RunJobs();

        rig.Vm.Tabs.Should().Equal(rig.Tab("a"), rig.Tab("d"));
        rig.Changes.Should().BeEmpty();
    }

    // ─── In the real window ────────────────────────────────────────────────

    /// <summary>Clicks a tab's ✕ in the real window, then types without clicking anywhere else.</summary>
    [AvaloniaTheory]
    [InlineData("a", "b", "a")]
    [InlineData("a", "c", "a")]
    [InlineData("c", "a", "c")]
    [InlineData("b", "a", "b")]
    [InlineData("a", "a", "b")]
    [InlineData("b", "b", "c")]
    [InlineData("c", "c", "b")]
    [InlineData("a", "b", "a", CloseSessionChoice.Close)]
    [InlineData("a", "b", "a", CloseSessionChoice.Detach)]
    [InlineData("a", "a", "b", CloseSessionChoice.Close)]
    public void AfterClickingATabsCross_TypingGoesToTheActiveTab(string active, string closed, string expected,
        CloseSessionChoice? answer = null)
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b c", answer is null ? "Close" : "Ask");
        var window = new MainWindow { Width = 1200, Height = 500, Quitting = { OpenSessions = () => 0 } };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        // The question is a window of its own, which takes the focus while it is open.
        rig.Vm.ConfirmCloseAsync = async _ =>
        {
            var button = new Button();
            var dialog = new Window { Content = button };
            dialog.Opened += (_, _) =>
            {
                button.Focus();
                Dispatcher.UIThread.Post(dialog.Close, DispatcherPriority.Background);
            };
            await dialog.ShowDialog(window);
            return answer!.Value;
        };
        window.Show();
        try
        {
            rig.Activate(active);
            Settle(window);
            window.KeyTextInput("1");
            rig.Got(active).Should().Be("1", "the active terminal has the keyboard to begin with");
            rig.Changes.Clear();

            Click(window, Cross(window, rig.Tab(closed)));
            Settle(window);

            rig.Vm.Tabs.Should().HaveCount(2);
            rig.Vm.ActiveTab.Should().BeSameAs(rig.Tab(expected));
            rig.Changes.Should().Equal(active == expected ? [] : [expected]);
            window.GetVisualDescendants().OfType<TabControl>().First().SelectedItem.Should().BeSameAs(rig.Tab(expected));
            window.KeyTextInput("2");
            rig.Got(expected).Should().Be(active == expected ? "12" : "2");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Clicks tab headers in the real window, then types without clicking anywhere else.</summary>
    [AvaloniaTheory]
    [InlineData("a", MouseButton.Left)]
    [InlineData("a a", MouseButton.Left)] // A double-click.
    [InlineData("b", MouseButton.Left)]
    [InlineData("b b", MouseButton.Left)]
    [InlineData("b a", MouseButton.Left)]
    [InlineData("a", MouseButton.Right)]
    [InlineData("a", MouseButton.Middle)]
    public void AfterClickingATab_TypingGoesToTheActiveTab(string clicked, MouseButton button)
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b");
        var window = new MainWindow { Width = 1200, Height = 500, Quitting = { OpenSessions = () => 0 } };
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        window.Show();
        try
        {
            rig.Activate("a");
            Settle(window);

            foreach (var name in clicked.Split(' '))
            {
                Click(window, Title(window, rig.Tab(name)), button);
                Settle(window);
            }
            foreach (var menu in window.GetVisualDescendants().OfType<Control>().Select(c => c.ContextMenu)) menu?.Close();
            foreach (var dialog in window.OwnedWindows.ToList()) dialog.Close();
            Settle(window);

            var expected = clicked[^1..];
            rig.Vm.ActiveTab.Should().BeSameAs(rig.Tab(expected));
            window.KeyTextInput("1");
            rig.Got(expected).Should().Be("1");
            rig.Got(expected == "a" ? "b" : "a").Should().BeEmpty();
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The active tab gives the keyboard back to its session as it is pressed, before the dialog opens, not after.</summary>
    [AvaloniaFact]
    public void DoubleClickingTheActiveTab_LeavesTheKeyboardWithTheRenameDialog()
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b");
        var window = new MainWindow { Width = 1200, Height = 500, Quitting = { OpenSessions = () => 0 } };
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        window.Show();
        try
        {
            rig.Activate("a");
            Settle(window);
            Click(window, Title(window, rig.Tab("a")));
            Click(window, Title(window, rig.Tab("a")));
            Settle(window);

            var dialog = window.OwnedWindows.Should().ContainSingle().Subject.Should().BeOfType<InputDialog>().Subject;
            var box = dialog.GetVisualDescendants().OfType<TextBox>().Single();
            box.IsFocused.Should().BeTrue();
            dialog.KeyTextInput("1");
            box.Text.Should().Be("1");
            rig.Got("a").Should().BeEmpty();

            dialog.Close();
            Settle(window);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// The tab's session ends by itself while its "close?" question is open. What is typed is for the question until
    /// that goes, and then for the active session.
    /// </summary>
    [AvaloniaFact]
    public void ATabThatGoesWhileADialogIsOpen_DoesntTakeTheKeyboardFromIt()
    {
        ThemeTestHost.FluentApp();
        var rig = new Rig("a b", "Ask");
        var window = new MainWindow { Width = 1200, Height = 500, Quitting = { OpenSessions = () => 0 } };
        window.FindControl<Grid>("MainContentGrid")!.DataContext = rig.Vm;
        var box = new TextBox();
        var dialog = new Window { Content = box };
        rig.Vm.ConfirmCloseAsync = async _ =>
        {
            await dialog.ShowDialog(window);
            return CloseSessionChoice.Cancel;
        };
        window.Show();
        try
        {
            rig.Activate("a");
            Settle(window);
            Click(window, Cross(window, rig.Tab("b")));
            Settle(window);
            Raise(window, "Deactivated");
            window.IsActive.Should().BeFalse();
            box.Focus();

            rig.EndByItself("b");
            Settle(window);
            rig.Vm.Tabs.Should().Equal(rig.Tab("a"));
            box.IsFocused.Should().BeTrue();
            dialog.KeyTextInput("1");
            box.Text.Should().Be("1");
            rig.Got("a").Should().BeEmpty();

            dialog.Close();
            Raise(window, "Activated");
            Settle(window);
            window.KeyTextInput("2");
            rig.Got("a").Should().Be("2");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>What the desktop tells a window when a dialog opens or closes over it. Headless windows stay active.</summary>
    private static void Raise(Window window, string platformEvent)
    {
        var platform = window.PlatformImpl!;
        ((Action?)platform.GetType().GetProperty(platformEvent)!.GetValue(platform))!.Invoke();
    }

    private static Button Cross(Window window, SessionTabViewModel tab) =>
        window.GetVisualDescendants().OfType<TabItem>().Single(i => i.DataContext == tab)
            .GetVisualDescendants().OfType<Button>().Single();

    private static TextBlock Title(Window window, SessionTabViewModel tab) =>
        window.GetVisualDescendants().OfType<TabItem>().Single(i => i.DataContext == tab)
            .GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && t.Text == tab.Title);

    private static void Click(Window window, Control control, MouseButton button = MouseButton.Left)
    {
        var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(at, button);
        window.MouseUp(at, button);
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
}
