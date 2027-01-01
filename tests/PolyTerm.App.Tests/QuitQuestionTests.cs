using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Quitting ends every open session, so PolyTerm asks first (issue #701).</summary>
[Collection("AppSettings")]
public sealed class QuitQuestionTests : IDisposable
{
    private readonly bool _savedSetting = App.Settings.AskBeforeQuitting;
    private readonly List<IProtocolSession> _open = [];
    private int _quits;

    public QuitQuestionTests() => App.Settings.AskBeforeQuitting = true;

    public void Dispose()
    {
        App.Settings.AskBeforeQuitting = _savedSetting;
        _open.Clear(); // So that a window a failed test left open closes without asking.
    }

    private static IProtocolSession Session(SessionState state) =>
        Mock.Of<IProtocolSession>(s => s.SessionId == Guid.NewGuid() && s.State == state);

    private MainViewModel MakeViewModel(params SessionState[] sessions)
    {
        _open.AddRange(sessions.Select(Session));
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var manager = new Mock<ISessionManager>();
        manager.Setup(m => m.ActiveSessions).Returns(() => [.. _open]);
        var tree = new ConnectionTreeViewModel(store.Object, manager.Object, Mock.Of<IProtocolRegistry>(), new FakeComPortWatcher());
        return new MainViewModel(manager.Object, tree);
    }

    private MainWindow ShowMain(params SessionState[] sessions)
    {
        // Not the window's DataContext, as its menu bar needs the app's themes.
        var vm = MakeViewModel(sessions);
        var main = new MainWindow { Quitting = { OpenSessions = () => vm.OpenSessionCount } };
        // As the lifetime's TryShutdown does.
        main.Quitting.TryQuit = () =>
        {
            _quits++;
            CloseFor(main, WindowCloseReason.ApplicationShutdown);
        };
        main.Show();
        return main;
    }

    /// <summary>Closes the window as Avalonia's desktop lifetime does, for a reason that <c>Close()</c> can't give.</summary>
    internal static void CloseFor(Window window, WindowCloseReason reason, bool isProgrammatic = true, bool force = false) =>
        typeof(Window).GetMethod("CloseCore", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, [reason, isProgrammatic, force]);

    private static ConfirmDialog? Question(MainWindow main)
    {
        Dispatcher.UIThread.RunJobs();
        return main.OwnedWindows.OfType<ConfirmDialog>().SingleOrDefault();
    }

    private static string? Message(ConfirmDialog question) => question.FindControl<TextBlock>("MessageLabel")!.Text;

    private static void Answer(ConfirmDialog question, string button)
    {
        question.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == button)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void WithNoSessions_ItClosesWithoutAsking()
    {
        var main = ShowMain();
        main.Close();
        Question(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public void ClosingTheWindow_Asks_AndQuitClosesIt()
    {
        var main = ShowMain(SessionState.Connected);
        main.Close();

        var question = Question(main);
        main.IsVisible.Should().BeTrue();
        Message(question!).Should().Be("1 open session will be disconnected.");

        Answer(question!, "Quit");
        main.IsVisible.Should().BeFalse();
        _quits.Should().Be(0, "closing the last window is what quits");
    }

    [AvaloniaFact]
    public void Quitting_Asks_AndQuitQuits()
    {
        var main = ShowMain(SessionState.Connected, SessionState.Reconnecting);
        main.Quitting.TryQuit();

        var question = Question(main);
        main.IsVisible.Should().BeTrue();
        Message(question!).Should().Be("2 open sessions will be disconnected.");

        Answer(question!, "Quit");
        main.IsVisible.Should().BeFalse();
        _quits.Should().Be(2, "the first was stopped to ask");
    }

    [AvaloniaFact]
    public void Cancel_KeepsPolyTermOpen_AndTheNextTimeAsksAgain()
    {
        var main = ShowMain(SessionState.Connected);
        main.Close();
        Answer(Question(main)!, "Cancel");

        main.IsVisible.Should().BeTrue();
        _open.Should().ContainSingle();
        Question(main).Should().BeNull();

        main.Close();
        main.IsVisible.Should().BeTrue();
        Question(main).Should().NotBeNull();
    }

    [AvaloniaFact]
    public void QuittingAgainWhileItAsks_DoesNotAskTwice()
    {
        var main = ShowMain(SessionState.Connected);
        main.Quitting.TryQuit();
        main.Quitting.TryQuit();
        var question = Question(main);
        question.Should().NotBeNull();

        main.Quitting.TryQuit();
        Question(main).Should().BeSameAs(question);
        main.IsVisible.Should().BeTrue();
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AComputerShuttingDown_IsNotHeldUp_EvenWhileItAsks(bool asking)
    {
        var main = ShowMain(SessionState.Connected);
        if (asking)
        {
            main.Close();
            Question(main).Should().NotBeNull();
        }

        CloseFor(main, WindowCloseReason.OSShutdown, isProgrammatic: false);
        Question(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    [Theory]
    [InlineData(WindowCloseReason.OSShutdown, false, false, true)]
    [InlineData(WindowCloseReason.OSShutdown, false, true, true)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false, true, true)]   // Logging out of Windows.
    [InlineData(WindowCloseReason.ApplicationShutdown, false, false, false)] // Quit in the macOS Dock menu.
    [InlineData(WindowCloseReason.ApplicationShutdown, true, true, false)]   // The Exit action.
    [InlineData(WindowCloseReason.WindowClosing, false, true, false)]        // The window's close button.
    public void TheEndOfTheUsersSession_IsToldApartFromQuitting(
        WindowCloseReason reason, bool isProgrammatic, bool onWindows, bool expected) =>
        WindowQuitting.IsEndOfSession(reason, isProgrammatic, onWindows).Should().Be(expected);

    [AvaloniaFact]
    public void AnUpdate_WhichHasAsked_IsNotAskedAgain()
    {
        var main = ShowMain(SessionState.Connected);
        main.Quitting.QuitForUpdate();
        // Shutdown raises Closing even though it can't be stopped.
        CloseFor(main, WindowCloseReason.ApplicationShutdown, force: true);
        Question(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    /// <summary>A log-out on Windows and Quit in the macOS Dock menu look the same, so the platform decides.</summary>
    [AvaloniaFact]
    public void AShutdownPolyTermDidNotStart_IsALogOutOnWindows_AndQuittingElsewhere()
    {
        var main = ShowMain(SessionState.Connected);
        CloseFor(main, WindowCloseReason.ApplicationShutdown, isProgrammatic: false);

        (Question(main) is null).Should().Be(OperatingSystem.IsWindows());
        main.IsVisible.Should().Be(!OperatingSystem.IsWindows());
    }

    [AvaloniaFact]
    public void AComputerShuttingDown_BeforeTheQuestionIsUp_LeavesNoQuestion()
    {
        var main = ShowMain(SessionState.Connected);
        main.Close();
        CloseFor(main, WindowCloseReason.OSShutdown, isProgrammatic: false);

        Question(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public void AMinimisedWindow_ComesBackAsItWas_ToAsk()
    {
        var main = ShowMain(SessionState.Connected);
        main.WindowState = WindowState.Maximized;
        main.WindowState = WindowState.Minimized;

        main.Close();

        Question(main).Should().NotBeNull();
        main.WindowState.Should().Be(WindowState.Maximized);
    }

    [AvaloniaFact]
    public void WhenAnotherWindowRefuses_QuittingAsksAgainNextTime()
    {
        var main = ShowMain(SessionState.Connected);
        main.Quitting.TryQuit();
        main.Quitting.TryQuit = () => _quits++; // As when another window stays open: the lifetime never gets to this one.

        Answer(Question(main)!, "Quit");
        (main.IsVisible, _quits).Should().Be((true, 2));

        main.Close();
        main.IsVisible.Should().BeTrue();
        Question(main).Should().NotBeNull();
    }

    [AvaloniaFact]
    public void ACloseThatIsRefusedAlready_IsNotAskedAbout()
    {
        var main = ShowMain(SessionState.Connected);
        main.Closing += (_, e) => e.Cancel = _open.Count > 0;
        main.Close();

        Question(main).Should().BeNull();
        main.IsVisible.Should().BeTrue();
    }

    [AvaloniaFact]
    public void TheAppsWindow_CountsItsOwnSessions()
    {
        using var host = new MainWindowHost();
        host.OpenTerminal();
        host.OpenTerminal();
        host.Window.Close();
        var question = Question(host.Window);
        Message(question!).Should().Be("2 open sessions will be disconnected.");
        Answer(question!, "Cancel");
    }

    /// <summary>Which way of quitting reaches Avalonia's desktop lifetime: only one of them can be refused.</summary>
    [AvaloniaFact]
    public void Exit_CanBeRefused_AndAnUpdateCannot()
    {
        var lifetime = new Mock<IClassicDesktopStyleApplicationLifetime>();
        var current = typeof(Application).GetField("_applicationLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!;
        current.SetValue(Application.Current, lifetime.Object);
        try
        {
            using var host = new MainWindowHost();
            host.Choose("action.app.exit");
            lifetime.Verify(l => l.TryShutdown(0), Times.Once);
            lifetime.Verify(l => l.Shutdown(It.IsAny<int>()), Times.Never);

            host.Window.Quitting.QuitForUpdate();
            lifetime.Verify(l => l.TryShutdown(It.IsAny<int>()), Times.Once);
            lifetime.Verify(l => l.Shutdown(0), Times.Once);
        }
        finally
        {
            current.SetValue(Application.Current, null);
        }
    }

    [AvaloniaFact]
    public void WithTheSettingOff_ItDoesNotAsk()
    {
        App.Settings.AskBeforeQuitting = false;
        var main = ShowMain(SessionState.Connected);
        main.Close();
        Question(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    [Fact]
    public void TheSettingIsOnByDefault_AndSavedUnderItsOwnName()
    {
        var settings = new AppSettings();
        settings.AskBeforeQuitting.Should().BeTrue();
        settings.AskBeforeQuitting = false;
        System.Text.Json.JsonSerializer.Serialize(settings).Should().Contain("\"askBeforeQuitting\":false");
    }

    [AvaloniaFact]
    public void ADetachedSession_StillCounts_AndAnEndedTabDoesNot()
    {
        var vm = MakeViewModel(SessionState.Connected);
        vm.DetachedSessions.Add(new DetachedSessionItem(_open[0].SessionId, "detached"));
        vm.OpenSessionCount.Should().Be(1);

        // The session manager forgets a session when it ends, whether or not its tab stays open.
        _open.Clear();
        vm.OpenSessionCount.Should().Be(0);
    }

    [AvaloniaTheory]
    [InlineData(SessionState.Created, 0)]
    [InlineData(SessionState.Connecting, 0)]
    [InlineData(SessionState.Connected, 1)]
    [InlineData(SessionState.Reconnecting, 1)]
    [InlineData(SessionState.Closing, 0)]
    [InlineData(SessionState.Closed, 0)]
    [InlineData(SessionState.Faulted, 0)]
    public void OnlyASessionThatWouldBeLost_Counts(SessionState state, int expected) =>
        MakeViewModel(state).OpenSessionCount.Should().Be(expected);
}
