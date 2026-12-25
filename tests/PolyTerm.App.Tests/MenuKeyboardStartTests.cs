using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Serial;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The first arrow key in a menu that was used before goes to an end of the menu, not on from the entry used last
/// time (issue #732). Real right-clicks and keys, on menus from each place that makes them.
/// </summary>
public sealed class MenuKeyboardStartTests
{
    // Before any control is made, or it doesn't get the theme's template.
    public MenuKeyboardStartTests() => ThemeTestHost.FluentApp();

    [AvaloniaTheory]
    [InlineData(PhysicalKey.Enter)]
    [InlineData(PhysicalKey.Escape)]
    public void GroupMenu_StartsAtItsFirstEntry(PhysicalKey closeWith)
    {
        using var rig = new Rig(new Border { Background = Avalonia.Media.Brushes.Gray, ContextMenu = GroupMenu() });
        rig.RightClick();
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Rename Group…");
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Group Colour");
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Ungroup", "the separator is skipped");
        rig.Press(closeWith);
        rig.MenuIsOpen.Should().BeFalse();

        rig.RightClick();
        rig.Highlighted.Should().BeNull("nothing is highlighted until a key is pressed");
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Rename Group…");
    }

    [AvaloniaFact]
    public void GroupMenu_StartsAtTheRightEnd_AfterItsSubmenuWasUsed()
    {
        using var rig = new Rig(new Border { Background = Avalonia.Media.Brushes.Gray, ContextMenu = GroupMenu() });
        for (var time = 0; time < 2; time++)
        {
            // The submenu's entries are made again each time the menu opens.
            rig.RightClick();
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Rename Group…");
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Group Colour");
            rig.Press(PhysicalKey.ArrowRight).Should().Be(TabColors.All[0], "a submenu starts at its first entry too");
            rig.Press(PhysicalKey.ArrowDown).Should().Be(TabColors.All[1]);
            rig.Press(PhysicalKey.Enter);
            rig.MenuIsOpen.Should().BeFalse();
        }

        rig.RightClick();
        rig.Press(PhysicalKey.ArrowUp).Should().Be("Close All Tabs", "Up starts from the end");
    }

    [AvaloniaFact]
    public void Submenu_StartsAtItsFirstEntry_WhenReopenedInTheSameMenu()
    {
        using var rig = new Rig(new Border { Background = Avalonia.Media.Brushes.Gray, ContextMenu = GroupMenu() });
        rig.RightClick();
        rig.Press(PhysicalKey.ArrowDown);
        rig.Press(PhysicalKey.ArrowDown);
        for (var time = 0; time < 2; time++)
        {
            rig.Press(PhysicalKey.ArrowRight).Should().Be(TabColors.All[0]);
            rig.Press(PhysicalKey.ArrowDown).Should().Be(TabColors.All[1]);
            rig.Press(PhysicalKey.ArrowLeft).Should().Be("Group Colour");
        }
    }

    [AvaloniaFact]
    public void GroupMenu_StartsAtItsFirstEntry_AfterAnEntryWasClicked()
    {
        using var rig = new Rig(new Border { Background = Avalonia.Media.Brushes.Gray, ContextMenu = GroupMenu() });
        rig.RightClick();
        var ungroup = ((Border)rig.Window.Content!).ContextMenu!.Items.OfType<MenuItem>().Single(i => i.Header is "Ungroup");
        var clicked = 0;
        ungroup.Click += (_, _) => clicked++;
        rig.Click(ungroup, MouseButton.Left);
        clicked.Should().Be(1);
        rig.MenuIsOpen.Should().BeFalse();

        rig.RightClick();
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Rename Group…");
    }

    [AvaloniaFact]
    public void AfterTheMouseHighlightsAnEntry_KeysGoOnFromThere()
    {
        using var rig = new Rig(new Border { Background = Avalonia.Media.Brushes.Gray, ContextMenu = GroupMenu() });
        rig.RightClick();
        var ungroup = ((Border)rig.Window.Content!).ContextMenu!.Items.OfType<MenuItem>().Single(i => i.Header is "Ungroup");
        rig.Window.MouseMove(Rig.CentreOf(ungroup, rig.Window));
        rig.Settle();
        rig.Highlighted.Should().Be("Ungroup");
        rig.Press(PhysicalKey.ArrowDown).Should().Be("Close All Tabs");
    }

    [AvaloniaFact]
    public void TerminalMenu_StartsAtItsFirstEntryThatCanBeUsed()
    {
        // With no session, Copy, Copy All, Paste and Select All are disabled, so the first is Increase font size.
        using var rig = new Rig(new TerminalSurface());
        for (var time = 0; time < 2; time++)
        {
            rig.RightClick();
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Increase font size");
            rig.Press(PhysicalKey.Enter);
        }
        rig.Window.Content.Should().BeOfType<TerminalSurface>().Which.IsFocused.Should().BeTrue();
    }

    [AvaloniaFact]
    public void ConnectionTreeMenus_StartAtTheirFirstEntry()
    {
        var ports = new Mock<IComPortWatcher>();
        ports.Setup(p => p.CurrentPorts).Returns([]);
        var treeVm = new ConnectionTreeViewModel(new Mock<IProfileStore>().Object, new Mock<ISessionManager>().Object,
            new Mock<IProtocolRegistry>().Object, ports.Object);
        // A folder can't be connected to, so its first entry, Connect, is hidden.
        var folder = new ConnectionNodeViewModel(new ConnectionProfile { Name = "Production", IsFolder = true }, treeVm);
        using var rig = new Rig(new MainWindow { Width = 1200, Height = 600, OpenSessions = () => 0 });
        var tree = rig.Window.GetVisualDescendants().OfType<TreeView>().Single();
        tree.ItemsSource = new[] { folder };
        rig.Settle();

        var row = tree.GetVisualDescendants().OfType<StackPanel>().Single(p => p.ContextMenu is not null);
        for (var time = 0; time < 2; time++)
        {
            rig.Click(row, MouseButton.Right);
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Edit…");
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Rename…");
            rig.Press(PhysicalKey.Escape);
            rig.MenuIsOpen.Should().BeFalse();
        }

        for (var time = 0; time < 2; time++)
        {
            rig.Click(tree, MouseButton.Right);
            rig.Press(PhysicalKey.ArrowDown).Should().Be("New Connection…");
            rig.Press(PhysicalKey.Escape);
            rig.MenuIsOpen.Should().BeFalse();
        }
    }

    // Avalonia opens a flyout menu with its first entry highlighted already, unlike a ContextMenu.

    [AvaloniaFact]
    public void TextBoxMenu_OpensOnItsFirstEntry()
    {
        using var rig = new Rig(new TextBox { Text = "some text" });
        ((TextBox)rig.Window.Content!).SelectAll();
        for (var time = 0; time < 2; time++)
        {
            rig.RightClick();
            rig.Highlighted.Should().Be("Cut");
            rig.Press(PhysicalKey.ArrowDown).Should().Be("Copy");
            rig.Press(PhysicalKey.Escape);
            rig.MenuIsOpen.Should().BeFalse();
        }
    }

    [AvaloniaFact]
    public void MenuFlyout_OpensOnItsFirstEntry()
    {
        // What the toolbar's » button shows.
        var flyout = new MenuFlyout { Items = { new MenuItem { Header = "one" }, new MenuItem { Header = "two" }, new MenuItem { Header = "three" } } };
        using var rig = new Rig(new Button { Content = "»", Flyout = flyout });
        for (var time = 0; time < 2; time++)
        {
            rig.Click((Control)rig.Window.Content!, MouseButton.Left);
            rig.Highlighted.Should().Be("one");
            rig.Press(PhysicalKey.ArrowDown).Should().Be("two");
            rig.Press(PhysicalKey.Enter);
            rig.MenuIsOpen.Should().BeFalse();
        }
    }

    private static ContextMenu GroupMenu()
    {
        var session = new Mock<IProtocolSession>();
        session.Setup(s => s.Profile).Returns(new ConnectionProfile { Name = "a", ProtocolId = "ssh" });
        return TabGroupMenu.Build(new SessionTabViewModel(session.Object), _ => { }, _ => { }, _ => { });
    }

    private sealed class Rig : IDisposable
    {
        public Rig(Control content) : this(new Window { Width = 600, Height = 600, Content = content }) { }

        public Rig(Window window)
        {
            Window = window;
            Window.Show();
            Settle();
        }

        public Window Window { get; }

        private object? Focused => Window.FocusManager!.GetFocusedElement();

        /// <summary>The entry the keyboard is on, which is also the highlighted one; null if it is on none.</summary>
        public string? Highlighted
        {
            get
            {
                if (Focused is not MenuItem item) return null;
                item.IsSelected.Should().BeTrue();
                return item.Header is TextBlock text ? text.Text : item.Header?.ToString();
            }
        }

        public bool MenuIsOpen => Window.GetVisualDescendants().OfType<MenuItem>().Any(i => i.FindAncestorOfType<OverlayPopupHost>() is not null);

        public static Point CentreOf(Control control, Window window) =>
            control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

        public void RightClick() => Click((Control)Window.Content!, MouseButton.Right);

        public void Click(Control control, MouseButton button)
        {
            var at = CentreOf(control, Window);
            Window.MouseMove(at);
            Window.MouseDown(at, button);
            Window.MouseUp(at, button);
            Settle();
            // Off the menu, so that the mouse doesn't highlight an entry.
            Window.MouseMove(new Point(1, 1));
            Settle();
        }

        /// <summary>Presses a key and says which entry is highlighted then.</summary>
        public string? Press(PhysicalKey key)
        {
            Window.KeyPressQwerty(key, RawInputModifiers.None);
            Window.KeyReleaseQwerty(key, RawInputModifiers.None);
            Settle();
            return Highlighted;
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose() => Window.Close();
    }
}
