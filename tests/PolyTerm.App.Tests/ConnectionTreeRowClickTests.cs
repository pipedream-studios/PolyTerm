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
/// Issue #844: a connection tree row takes clicks across its whole highlight, its indent and its top and bottom edges included.
/// These click with the mouse rather than raising events on the row, as the bug was in which control got the click.
/// </summary>
public sealed class ConnectionTreeRowClickTests
{
    private static readonly ConnectionProfile Folder = new() { Id = Guid.NewGuid(), Name = "Prod", IsFolder = true };
    private static readonly ConnectionProfile Nested = new() { Id = Guid.NewGuid(), Name = "web", ProtocolId = "ssh", ParentId = Folder.Id };
    private static readonly ConnectionProfile Root = new() { Id = Guid.NewGuid(), Name = "test", ProtocolId = "ssh" };

    private static async Task WithTreeAsync(Func<MainWindow, TreeView, Mock<ISessionManager>, Task> test)
    {
        var store = new Mock<IProfileStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Folder, Nested, Root]);
        var sessions = new Mock<ISessionManager>();
        // Never finishes connecting: only the attempt matters here.
        sessions.Setup(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<IProtocolSession>().Task);
        var ports = new Mock<IComPortWatcher>();
        ports.Setup(p => p.CurrentPorts).Returns([]);
        var vm = new ConnectionTreeViewModel(store.Object, sessions.Object, Mock.Of<IProtocolRegistry>(), ports.Object);
        await vm.LoadAsync();
        await Dispatcher.UIThread.InvokeAsync(() => { });
        vm.RootNodes.Single(n => n.Name == "Prod").IsExpanded = true;

        ThemeTestHost.FluentApp();
        var window = new MainWindow { Width = 1200, Height = 500, Quitting = { OpenSessions = () => 0 } };
        // Not the window's own DataContext, as its menu bar needs the app's themes.
        window.FindControl<Grid>("MainContentGrid")!.DataContext = new MainViewModel(sessions.Object, vm);
        window.Show();
        try
        {
            Settle(window);
            await test(window, window.GetVisualDescendants().OfType<TreeView>().Single(), sessions);
        }
        finally
        {
            window.Close();
        }
    }

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        // Hit testing uses the last rendered frame.
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static TreeViewItem Row(TreeView tree, string name) =>
        tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(r => r.DataContext is ConnectionNodeViewModel node && node.Name == name);

    /// <summary>The part of the row that is highlighted, in window coordinates. Leaves out a folder's children.</summary>
    private static Rect Highlight(TreeViewItem row, Window window)
    {
        var part = row.GetVisualDescendants().OfType<Border>().First(b => b.Name == "PART_LayoutRoot");
        return new Rect(part.TranslatePoint(default, window)!.Value, part.Bounds.Size);
    }

    private static void Click(Window window, Point at, MouseButton button)
    {
        window.MouseMove(at);
        window.MouseDown(at, button);
        window.MouseUp(at, button);
        Settle(window);
    }

    [AvaloniaTheory]
    [InlineData("test")]
    [InlineData("Prod")]
    [InlineData("web")]
    public Task RightClickAnywhereOnTheHighlight_OpensThatRowsMenu(string name) => WithTreeAsync((window, tree, _) =>
    {
        var row = Row(tree, name);
        var area = Highlight(row, window);
        area.Width.Should().BeApproximately(tree.Bounds.Width, 1, "the highlight is as wide as the tree");

        Point[] points =
        [
            new(area.Right - 3, area.Center.Y),
            new(area.X + 2, area.Center.Y),
            new(area.Center.X, area.Y + 1),
            new(area.Center.X, area.Bottom - 1),
        ];
        foreach (var point in points)
        {
            Click(window, point, MouseButton.Right);

            tree.GetVisualDescendants().OfType<Control>().Where(c => c.ContextMenu?.IsOpen == true)
                .Should().Equal([row], $"a right-click at {point} is on that row, in {area}");
            tree.ContextMenu!.IsOpen.Should().BeFalse();
            row.ContextMenu!.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Connect"))
                .IsVisible.Should().Be(name != "Prod", "the menu is for the clicked row");

            row.ContextMenu.Close();
            Settle(window);
        }
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task RightClickBelowTheLastRow_OpensTheTreesMenu() => WithTreeAsync((window, tree, _) =>
    {
        var last = tree.GetVisualDescendants().OfType<TreeViewItem>().Max(r => Highlight(r, window).Bottom);

        Click(window, new Point(tree.TranslatePoint(default, window)!.Value.X + 40, last + 40), MouseButton.Right);

        tree.ContextMenu!.IsOpen.Should().BeTrue();
        return Task.CompletedTask;
    });

    [AvaloniaFact]
    public Task DoubleClickAtTheRowsEdge_Connects() => WithTreeAsync((window, tree, sessions) =>
    {
        var area = Highlight(Row(tree, "web"), window);
        var edge = new Point(area.Right - 3, area.Y + 1);

        Click(window, edge, MouseButton.Left);
        Click(window, edge, MouseButton.Left);

        sessions.Verify(s => s.OpenAsync(Nested.Id, It.IsAny<CancellationToken>()), Times.Once);
        sessions.Verify(s => s.OpenAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once);
        return Task.CompletedTask;
    });
}
