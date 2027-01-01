using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Moq;
using PolyTerm.App.Actions;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Customising, saving and resetting the two toolbars from the real main window. Saving writes settings.json, so
/// POLYTERM_DATA_DIR points at a temporary directory for the duration.
/// </summary>
[Collection("AppSettings")]
public sealed class WindowToolbarsTests : IDisposable
{
    private const string Main = ToolbarLayoutStore.Main, Sftp = ToolbarLayoutStore.Sftp;

    private readonly Dictionary<string, JsonElement>? _originalToolbars = App.Settings.Toolbars;
    private readonly string? _originalDataDir = Environment.GetEnvironmentVariable("POLYTERM_DATA_DIR");
    private readonly string _dataDir = Directory.CreateTempSubdirectory("polyterm-window-toolbars-").FullName;

    public WindowToolbarsTests()
    {
        Environment.SetEnvironmentVariable("POLYTERM_DATA_DIR", _dataDir);
        App.Settings.Toolbars = null;
    }

    public void Dispose()
    {
        App.Settings.Toolbars = _originalToolbars;
        Environment.SetEnvironmentVariable("POLYTERM_DATA_DIR", _originalDataDir);
        Directory.Delete(_dataDir, recursive: true);
    }

    private static MainToolbar Toolbar(MainWindowHost host) => host.Window.FindControl<MainToolbar>("Toolbar")!;

    private static List<string> Buttons(Visual bar) =>
        [.. bar.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).Select(b => ((b.DataContext as SftpToolbarButton)?.Action ?? b.DataContext as UiAction)?.Id).OfType<string>()];

    /// <summary>The window with the tiles, which mustn't block the main one: tiles are dragged between the two.</summary>
    private static ToolbarPaletteWindow Palette(MainWindowHost host)
    {
        host.Settle();
        var palette = host.Window.OwnedWindows.Should().ContainSingle().Subject.Should().BeOfType<ToolbarPaletteWindow>().Subject;
        palette.IsDialog.Should().BeFalse();
        return palette;
    }

    private static void Press(MainWindowHost host, Window window, string button)
    {
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == button)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        host.Settle();
    }

    private static int IndexOf(ToolbarPaletteWindow palette, string id) =>
        palette.Editor.Current.Select(e => e.Id).ToList().IndexOf(id);

    /// <summary>Opens the menu of the toolbar at <paramref name="owner"/>, and chooses an entry of it or only says whether it can be chosen.</summary>
    private static bool FromTheMenuOf(MainWindowHost host, Control owner, string header, bool choose = true)
    {
        var menu = owner.ContextMenu!;
        owner.RaiseEvent(new ContextRequestedEventArgs());
        host.Settle();
        var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == header);
        var enabled = item.IsEnabled;
        if (choose && enabled) item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        host.Settle();
        return enabled;
    }

    private static Control MainMenuOwner(MainWindowHost host) => (Control)Toolbar(host).Parent!;

    private static SftpBrowserView Panel(MainWindowHost host) =>
        host.Window.GetVisualDescendants().OfType<SftpBrowserView>().Single(v => v.IsEffectivelyVisible);

    private static Control SftpMenuOwner(MainWindowHost host) =>
        Panel(host).GetVisualDescendants().OfType<Control>().First(c => c.ContextMenu?.Items.OfType<MenuItem>().Any(i => i.Header as string == "Customise toolbar…") == true);

    private static void OpenPanel(MainWindowHost host)
    {
        var files = new Mock<IFileTransferChannel>();
        files.SetupGet(c => c.InitialDirectory).Returns("/home/user");
        files.Setup(c => c.ListAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        host.OpenTerminal(files.Object);
        host.Vm.ActiveTab!.ToggleSftpPanel();
        host.Settle();
    }

    [AvaloniaTheory]
    [InlineData("Done", true)]
    [InlineData("Cancel", false)]
    public void CustomisingTheMainToolbar_SavesOnlyWhenDone(string answer, bool saved)
    {
        using var host = new MainWindowHost();
        var before = Buttons(Toolbar(host));
        before.Should().Contain("action.shell.new");

        host.Choose("action.toolbar.customise");
        var palette = Palette(host);
        palette.Editor.Toolbar.Should().Be(Main);
        Toolbar(host).IsEditing.Should().BeTrue();
        Buttons(Toolbar(host)).Should().BeEmpty("the tiles stand in for them");
        palette.Editor.Remove(IndexOf(palette, "action.shell.new"));
        Press(host, palette, answer);

        host.Window.OwnedWindows.Should().BeEmpty();
        Toolbar(host).IsEditing.Should().BeFalse();
        Buttons(Toolbar(host)).Should().Equal(saved ? before.Where(id => id != "action.shell.new") : before);
        App.Toolbars.IsCustomised(Main).Should().Be(saved);
        File.Exists(Path.Combine(_dataDir, "settings.json")).Should().Be(saved);
        App.Toolbars.IsCustomised(Sftp).Should().BeFalse();
    }

    [AvaloniaFact]
    public void TheMainToolbarsOwnMenu_CustomisesIt_AndResetsItOnceSomethingIsSaved()
    {
        using var host = new MainWindowHost();
        var before = Buttons(Toolbar(host));
        FromTheMenuOf(host, MainMenuOwner(host), "Reset to default", choose: false).Should().BeFalse("nothing is saved");

        FromTheMenuOf(host, MainMenuOwner(host), "Customise toolbar…").Should().BeTrue();
        var palette = Palette(host);
        palette.Editor.Remove(0);
        Press(host, palette, "Done");
        Buttons(Toolbar(host)).Should().HaveCount(before.Count - 1);

        FromTheMenuOf(host, MainMenuOwner(host), "Reset to default").Should().BeTrue();
        Buttons(Toolbar(host)).Should().Equal(before);
        App.Toolbars.IsCustomised(Main).Should().BeFalse();
        FromTheMenuOf(host, MainMenuOwner(host), "Reset to default", choose: false).Should().BeFalse();
    }

    /// <summary>So that an action a later build adds still reaches a toolbar that only looks different.</summary>
    [AvaloniaFact]
    public void ChangingOnlyTheLook_SavesNoItems_AndCanBeReset()
    {
        using var host = new MainWindowHost();
        host.Choose("action.toolbar.customise");
        var palette = Palette(host);
        palette.Editor.ShowLabels = false;
        Press(host, palette, "Done");

        App.Toolbars.IsCustomised(Main).Should().BeFalse();
        App.Toolbars.GetOptions(Main).ShowLabels.Should().BeFalse();
        FromTheMenuOf(host, MainMenuOwner(host), "Reset to default").Should().BeTrue();
        App.Toolbars.GetOptions(Main).IsDefault.Should().BeTrue();
    }

    [AvaloniaFact]
    public void PuttingTheDefaultsBackInTheEditor_LeavesNothingSaved()
    {
        App.Toolbars.Set(Main, ["action.shell.new"]);
        using var host = new MainWindowHost();
        Buttons(Toolbar(host)).Should().Equal("action.shell.new");

        host.Choose("action.toolbar.customise");
        var palette = Palette(host);
        palette.Editor.ResetToDefault();
        Press(host, palette, "Done");

        App.Settings.Toolbars.Should().BeNullOrEmpty();
        Buttons(Toolbar(host)).Should().HaveCountGreaterThan(1);
    }

    [AvaloniaTheory]
    [InlineData("Done", true)]
    [InlineData("Cancel", false)]
    public void CustomisingTheSftpToolbar_SavesOnlyWhenDone_AndOnlyThatOne(string answer, bool saved)
    {
        using var host = new MainWindowHost();
        OpenPanel(host);
        var (before, main) = (Buttons(Panel(host)), Buttons(Toolbar(host)));
        before.Should().Contain("action.sftp.refresh");

        host.Choose("action.sftp.customiseToolbar");
        var palette = Palette(host);
        palette.Editor.Toolbar.Should().Be(Sftp);
        (Panel(host).IsEditing, Toolbar(host).IsEditing).Should().Be((true, false));
        palette.Editor.Remove(IndexOf(palette, "action.sftp.refresh"));
        Press(host, palette, answer);

        Panel(host).IsEditing.Should().BeFalse();
        Buttons(Panel(host)).Should().Equal(saved ? before.Where(id => id != "action.sftp.refresh") : before);
        Buttons(Toolbar(host)).Should().Equal(main);
        (App.Toolbars.IsCustomised(Sftp), App.Toolbars.IsCustomised(Main)).Should().Be((saved, false));
    }

    [AvaloniaFact]
    public void TheSftpToolbarsOwnMenu_CustomisesIt_AndResetsItOnceSomethingIsSaved()
    {
        using var host = new MainWindowHost();
        OpenPanel(host);
        var before = Buttons(Panel(host));
        FromTheMenuOf(host, SftpMenuOwner(host), "Reset to default", choose: false).Should().BeFalse("nothing is saved");

        FromTheMenuOf(host, SftpMenuOwner(host), "Customise toolbar…").Should().BeTrue();
        var palette = Palette(host);
        palette.Editor.Remove(IndexOf(palette, "action.sftp.refresh"));
        Press(host, palette, "Done");
        Buttons(Panel(host)).Should().NotContain("action.sftp.refresh");

        FromTheMenuOf(host, SftpMenuOwner(host), "Reset to default").Should().BeTrue();
        Buttons(Panel(host)).Should().Equal(before);
        App.Toolbars.IsCustomised(Sftp).Should().BeFalse();
    }

    [AvaloniaFact]
    public void OneToolbarIsEditedAtATime()
    {
        using var host = new MainWindowHost();
        OpenPanel(host);

        host.Choose("action.toolbar.customise");
        var palette = Palette(host);
        host.Choose("action.toolbar.customise");
        host.Choose("action.sftp.customiseToolbar");
        Palette(host).Should().BeSameAs(palette);
        Panel(host).IsEditing.Should().BeFalse();
        Press(host, palette, "Cancel");

        host.Choose("action.sftp.customiseToolbar");
        var next = Palette(host);
        next.Editor.Toolbar.Should().Be(Sftp);
        Press(host, next, "Cancel");
    }

    [AvaloniaFact]
    public void AWindowThatHasClosed_NoLongerFollowsTheToolbars()
    {
        var host = new MainWindowHost();
        var toolbar = Toolbar(host);
        var items = toolbar.GetVisualDescendants().OfType<ItemsControl>().First();
        host.Dispose();
        var shown = items.ItemsSource;

        App.Toolbars.Set(Main, ["action.shell.new"]);

        items.ItemsSource.Should().BeSameAs(shown);
    }
}
