using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Covers the toolbar running out of room (issue #455): what moves into the ⋯ menu, in which order, and what comes back.</summary>
public sealed class ToolbarOverflowTests : IDisposable
{
    public void Dispose() => IconLibrary.Use(null);

    private sealed record Rig(Window Window, MainToolbar Toolbar, MainViewModel ViewModel)
    {
        public OverflowPanel Panel => Toolbar.GetVisualDescendants().OfType<OverflowPanel>().Single();

        public IReadOnlyList<Button> Buttons => Toolbar.GetVisualDescendants().OfType<Button>().ToList();

        public Button More => Buttons.Single(b => AutomationProperties.GetAutomationId(b) == "ToolbarButton.overflow");

        /// <summary>The actions' labels, for the buttons that show.</summary>
        public IEnumerable<string> VisibleLabels =>
            Buttons.Where(b => b.IsEffectivelyVisible && b != More).Select(b => AutomationProperties.GetName(b) ?? "");

        public void Resize(double width)
        {
            Window.Width = width;
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Rig Show(double width, params string[] items)
    {
        var host = new ActionTestHost();
        var viewModel = ActionTestHost.MakeViewModel();
        var registry = new ActionRegistry(viewModel, host.Handlers);
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(registry, items.Length > 0 ? items : ToolbarLayout.DefaultMain));
        var window = new Window { Width = width, Height = 200 };
        window.Styles.Add(new FluentTheme());
        window.Content = toolbar;
        window.Show();
        var rig = new Rig(window, toolbar, viewModel);
        rig.Resize(width);
        return rig;
    }

    [AvaloniaFact]
    public void WithRoomForEverything_ThereIsNoMoreButton()
    {
        var rig = Show(1200);

        rig.More.IsEffectivelyVisible.Should().BeFalse();
        rig.Panel.Overflowed.Should().BeEmpty();
        rig.VisibleLabels.Should().Equal("New", "Quick", "Shell", "SFTP", "Record", "Multiview", "Broadcast", "Macros", "Exit");
    }

    [AvaloniaFact]
    public void TheDefaultToolbar_NeedsNoMoreButtonAtTheMinimumWindowWidth()
    {
        // MainWindow.MinWidth is 800. This is the default layout with no tab open, so its recording buttons are hidden.
        var rig = Show(800);

        rig.More.IsEffectivelyVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public void Narrowing_MovesTheEndOfTheLeftGroupIntoTheMenu_AndKeepsTheRightGroup()
    {
        var rig = Show(1200);

        rig.Resize(400);

        rig.More.IsEffectivelyVisible.Should().BeTrue();
        var shown = rig.VisibleLabels.ToList();
        shown.Should().StartWith("New");
        shown.Should().EndWith("Exit");
        shown.Should().NotContain("Macros");
        rig.Panel.Overflowed.OfType<UiAction>().Select(a => a.Label).Should().Contain("Macros");
        rig.Panel.Bounds.Right.Should().BeLessThanOrEqualTo(400);
    }

    [AvaloniaFact]
    public void Widening_BringsEveryButtonBack()
    {
        var rig = Show(1200);
        rig.Resize(400);
        rig.More.IsEffectivelyVisible.Should().BeTrue();

        rig.Resize(1200);

        rig.More.IsEffectivelyVisible.Should().BeFalse();
        rig.Panel.Overflowed.Should().BeEmpty();
        rig.VisibleLabels.Should().Equal("New", "Quick", "Shell", "SFTP", "Record", "Multiview", "Broadcast", "Macros", "Exit");
    }

    [AvaloniaFact]
    public void RightAlignedItems_GoOnlyOnceTheLeftGroupIsEmpty()
    {
        var rig = Show(1200);

        rig.Resize(60);

        rig.VisibleLabels.Should().BeEmpty();
        rig.Panel.Overflowed.OfType<UiAction>().Select(a => a.Label).Should().EndWith("Exit");
    }

    [AvaloniaFact]
    public void TheMenu_HasTheOverflowedActions_WithTheirState()
    {
        var rig = Show(1200);
        rig.ViewModel.BroadcastEnabled = true;
        rig.Resize(400);

        var menu = MainToolbar.BuildMenu(rig.Panel.Overflowed);

        var entries = menu.Items.OfType<MenuItem>().ToList();
        entries.Select(e => e.Header).Should().Contain("Broadcast");
        entries.Single(e => (string?)e.Header == "Broadcast").IsChecked.Should().BeTrue();
        entries.Single(e => (string?)e.Header == "Broadcast").Command.Should().NotBeNull();
        menu.Items.Should().NotBeEmpty();
        menu.Items[0].Should().NotBeOfType<Separator>();
        menu.Items[^1].Should().NotBeOfType<Separator>();
    }

    [AvaloniaFact]
    public void AMovedButton_KeepsFollowingItsAction()
    {
        var rig = Show(1200);
        rig.Resize(400);
        var broadcast = rig.Buttons.Single(b => AutomationProperties.GetAutomationId(b) == "ToolbarButton.action.broadcast.toggle");
        broadcast.IsEffectivelyVisible.Should().BeFalse();

        rig.ViewModel.BroadcastEnabled = true;
        Dispatcher.UIThread.RunJobs();
        rig.Resize(1200);

        broadcast.IsEffectivelyVisible.Should().BeTrue();
        broadcast.Classes.Should().Contain("checked");
    }
}
