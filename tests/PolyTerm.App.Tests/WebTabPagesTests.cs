using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using PolyTerm.Protocols.Web;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// A web tab's page stays in the window for as long as its tab is open (issue #734). There is no browser in a headless
/// window, so these check the control that owns it, which must be the same one and never leave the window.
/// </summary>
public sealed class WebTabPagesTests : IDisposable
{
    private readonly Mock<ISessionManager> _sessions = new();
    private readonly MainViewModel _vm;
    private readonly MainWindow _window;
    private readonly List<string> _left = [];

    public WebTabPagesTests()
    {
        ThemeTestHost.FluentApp();
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ConnectionProfile>());
        var ports = Mock.Of<IComPortWatcher>(w => w.CurrentPorts == Array.Empty<PolyTerm.Protocols.Serial.DetectedComPort>());
        _vm = new MainViewModel(_sessions.Object,
            new ConnectionTreeViewModel(store.Object, _sessions.Object, Mock.Of<IProtocolRegistry>(), ports));
        _window = new MainWindow { Width = 1200, Height = 500, OpenSessions = () => 0 };
        _window.FindControl<Grid>("MainContentGrid")!.DataContext = _vm;
        _window.Show();
    }

    public void Dispose() => _window.Close();

    private SessionTabViewModel Open(string name, bool web)
    {
        var id = Guid.NewGuid();
        var profile = new ConnectionProfile { Name = name, ProtocolId = web ? "https" : "ssh" };
        var session = web
            ? Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile && s.State == SessionState.Connected
                && s.Web == new WebChannel(new Uri($"https://{name}.test/")))
            : Mock.Of<IProtocolSession>(s => s.SessionId == id && s.Profile == profile && s.State == SessionState.Connected
                && s.Terminal == Mock.Of<ITerminalChannel>());
        _sessions.Setup(s => s.CloseAsync(id, It.IsAny<CancellationToken>())).Returns(() =>
        {
            _sessions.Raise(s => s.SessionClosed += null, _sessions.Object, new SessionEventArgs { Session = session, EndedByRequest = true });
            return Task.CompletedTask;
        });
        _sessions.Raise(s => s.SessionOpened += null, _sessions.Object, new SessionEventArgs { Session = session });
        Settle();
        return _vm.Tabs.Single(t => t.SessionId == id);
    }

    private WebSurface[] Pages() => _window.GetVisualDescendants().OfType<WebSurface>().ToArray();

    private WebSurface Page(SessionTabViewModel tab)
    {
        var page = Pages().Single(p => p.DataContext == tab);
        page.DetachedFromVisualTree += (_, _) => _left.Add(tab.Profile.Name);
        return page;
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

    [AvaloniaFact]
    public void SwitchingTabs_HidesAPage_AndShowsTheSameOneAgain()
    {
        var a = Open("a", web: true);
        var pageA = Page(a);
        var b = Open("b", web: true);
        var pageB = Page(b);
        pageA.IsEffectivelyVisible.Should().BeFalse();
        pageB.IsEffectivelyVisible.Should().BeTrue();

        var shell = Open("shell", web: false);
        pageA.IsEffectivelyVisible.Should().BeFalse();
        pageB.IsEffectivelyVisible.Should().BeFalse();

        Activate(a);
        pageA.IsEffectivelyVisible.Should().BeTrue();
        pageB.IsEffectivelyVisible.Should().BeFalse();
        Activate(shell);
        Activate(b);
        pageB.IsEffectivelyVisible.Should().BeTrue();

        Pages().Should().BeEquivalentTo([pageA, pageB]);
        _left.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ClosingAnotherTab_KeepsThePage_AndClosingItsOwnRemovesIt()
    {
        var a = Open("a", web: true);
        var b = Open("b", web: true);
        var shell = Open("shell", web: false);
        Activate(a);
        var page = Page(a);
        Page(b);

        _vm.CloseTabCommand.Execute(shell);
        Settle();
        _left.Should().BeEmpty();
        _vm.CloseTabCommand.Execute(b);
        Settle();
        _left.Should().Equal("b");
        page.IsEffectivelyVisible.Should().BeTrue();

        _vm.CloseTabCommand.Execute(a);
        Settle();
        Pages().Should().BeEmpty();
    }

    [AvaloniaFact]
    public void JoiningATabGroup_WhichMovesTheTab_KeepsThePage()
    {
        var a = Open("a", web: true);
        var shell = Open("shell", web: false);
        var b = Open("b", web: true);
        Page(a);
        var page = Page(b);

        var group = _vm.Groups.GetOrCreate("prod");
        _vm.Groups.SetGroup(a, group);
        _vm.Groups.SetGroup(b, group);
        Settle();

        _vm.Tabs.Should().Equal(a, b, shell);
        _left.Should().BeEmpty();
        page.IsEffectivelyVisible.Should().BeTrue();
    }

    [AvaloniaFact]
    public void ThePage_FillsTheTabsContent()
    {
        var a = Open("a", web: true);
        var page = Page(a);
        var tabs = _window.GetVisualDescendants().OfType<TabControl>().First();
        var content = tabs.GetVisualDescendants().OfType<SessionContentGrid>().Single();

        page.Bounds.Size.Should().Be(content.Bounds.Size);
        page.TranslatePoint(default, _window).Should().Be(content.TranslatePoint(default, _window));
    }
}
