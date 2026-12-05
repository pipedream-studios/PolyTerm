using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers editing a toolbar with the keys (issue #477): on the toolbar being edited (<see cref="ToolbarEditStrip"/>),
/// the arrow keys choose a tile, Alt with an arrow moves it and Delete takes it off; in the palette
/// (<see cref="ToolbarPaletteWindow"/>), the arrow keys choose a tile and Enter adds it after the chosen one; F6
/// goes between them. These press the keys and check the editor's items.
/// </summary>
public sealed class ToolbarEditKeysTests : IDisposable
{
    private const string Sep = ToolbarLayout.Separator;
    private const string Spacer = ToolbarLayout.Spacer;
    private static readonly string[] Items = ["action.connection.new", Sep, "action.macros.manage", Spacer, "action.app.exit"];

    private readonly ActionTestHost _host = new();
    private readonly ActionRegistry _registry;

    public ToolbarEditKeysTests() => _registry = new ActionRegistry(ActionTestHost.MakeViewModel(), _host.Handlers);

    public void Dispose()
    {
        _host.Dispose();
        IconLibrary.Use(null);
    }

    private ToolbarEditor Edit(string[]? items = null) =>
        new(_registry, items ?? Items, ToolbarOptions.Default, ToolbarLayout.DefaultMain);

    private ToolbarEditor EditSftp() =>
        new(_registry, [.. ToolbarLayout.DefaultSftp], ToolbarOptions.Default, ToolbarLayout.DefaultSftp, ToolbarLayoutStore.Sftp);

    private sealed record Editing(Window Main, ToolbarEditStrip Strip, ToolbarPaletteWindow Palette, ToolbarEditor Editor);

    /// <summary>
    /// A main window with the strip, and the palette it owns, as the app has them. Each has a control theme before
    /// its content, or an ItemsControl builds nothing; the palette builds its content first, so it is put in again.
    /// </summary>
    private static Editing Open(ToolbarEditor editor)
    {
        var strip = new ToolbarEditStrip(editor);
        var main = new Window { Width = 1200, Height = 300 };
        main.Styles.Add(new FluentTheme());
        main.Content = strip;
        main.Show();

        var palette = new ToolbarPaletteWindow(editor);
        palette.Styles.Add(new FluentTheme());
        var content = palette.Content;
        palette.Content = null;
        palette.Content = content;
        palette.Show(main);
        Dispatcher.UIThread.RunJobs();
        return new Editing(main, strip, palette, editor);
    }

    private static readonly Dictionary<Key, PhysicalKey> Physical = new()
    {
        [Key.Left] = PhysicalKey.ArrowLeft, [Key.Right] = PhysicalKey.ArrowRight,
        [Key.Up] = PhysicalKey.ArrowUp, [Key.Down] = PhysicalKey.ArrowDown,
        [Key.Home] = PhysicalKey.Home, [Key.End] = PhysicalKey.End,
        [Key.Delete] = PhysicalKey.Delete, [Key.Back] = PhysicalKey.Backspace,
        [Key.Enter] = PhysicalKey.Enter, [Key.Space] = PhysicalKey.Space,
        [Key.F6] = PhysicalKey.F6, [Key.Tab] = PhysicalKey.Tab, [Key.Escape] = PhysicalKey.Escape,
    };

    private static void Press(Window window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, Physical[key], null);
        window.KeyRelease(key, modifiers, Physical[key], null);
        Dispatcher.UIThread.RunJobs();
    }

    private static object? Focused(Window window) => window.FocusManager?.GetFocusedElement();

    private static ToolbarTile? FocusedTile(Window window) => Focused(window) as ToolbarTile;

    private static List<ToolbarTile> PaletteActionTiles(ToolbarPaletteWindow palette) =>
        palette.GetVisualDescendants().OfType<ItemsControl>().Single(i => i.ItemsSource == palette.Editor.Available)
            .GetVisualDescendants().OfType<ToolbarTile>().ToList();

    private static void FocusStripTile(Editing e, int index)
    {
        e.Strip.TileAt(index)!.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();
    }

    // ---- the palette ----

    [AvaloniaFact]
    public void Palette_OpensWithTheFirstActionsTileFocused_AndNothingChosen()
    {
        var e = Open(Edit());

        FocusedTile(e.Palette)!.Entry.Should().Be(e.Editor.Available[0]);
        e.Editor.Chosen.Should().Be(-1);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Palette_ArrowKeys_GoBetweenTiles_AndHomeAndEnd_ToTheEnds()
    {
        var e = Open(Edit());
        var available = e.Editor.Available;

        Press(e.Palette, Key.Right);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[1]);
        Press(e.Palette, Key.Down);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[2]);
        Press(e.Palette, Key.Left);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[1]);
        Press(e.Palette, Key.End);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[^1]);
        Press(e.Palette, Key.Right);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[^1], "the last tile stays put");
        Press(e.Palette, Key.Home);
        FocusedTile(e.Palette)!.Entry.Should().Be(available[0]);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Palette_Enter_AddsTheTileAtTheEnd_WhenNothingIsChosen_AndSaysSo()
    {
        var e = Open(Edit());
        var entry = e.Editor.Available[0];
        var next = e.Editor.Available[1];

        Press(e.Palette, Key.Enter);

        e.Editor.ToItems().Should().Equal([.. Items, entry.Id]);
        e.Editor.Available.Should().NotContain(entry);
        e.Palette.Status.Should().Be($"Added {entry.Title} after Exit, 6 of 6.");
        FocusedTile(e.Palette)!.Entry.Should().Be(next, "the keys stay on the tile that took its place");
        e.Palette.IsVisible.Should().BeTrue("Enter on a tile doesn't choose Done");
        e.Palette.Accepted.Should().BeFalse();
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Palette_Space_AddsAfterTheChosenButton_InOrder()
    {
        var e = Open(Edit());
        e.Editor.Chosen = 0;
        var first = e.Editor.Available[0];
        var second = e.Editor.Available[1];

        Press(e.Palette, Key.Space);
        Press(e.Palette, Key.Space);

        e.Editor.ToItems().Should().Equal(["action.connection.new", first.Id, second.Id, .. Items[1..]]);
        e.Palette.Status.Should().Be($"Added {second.Title} after {first.Title}, 3 of 7.");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Palette_LayoutTiles_AddASeparator_AndRefuseASecondSpacer()
    {
        var e = Open(Edit());
        var layout = e.Palette.GetVisualDescendants().OfType<WrapPanel>()
            .Single(p => p.Children.OfType<ToolbarTile>().Any(t => t.Entry.IsSeparator));
        var separator = layout.Children.OfType<ToolbarTile>().First();
        separator.Focus(NavigationMethod.Tab);
        Dispatcher.UIThread.RunJobs();

        Press(e.Palette, Key.Enter);
        e.Editor.ToItems().Should().Equal([.. Items, Sep]);

        Press(e.Palette, Key.Right);
        FocusedTile(e.Palette)!.Entry.IsSpacer.Should().BeTrue();
        Press(e.Palette, Key.Enter);
        e.Editor.ToItems().Should().Equal([.. Items, Sep]);
        e.Palette.Status.Should().Be("The toolbar has a spacer already.");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Palette_Tab_ReachesEachGroupOfTilesOnce_ThenTheLookControls()
    {
        var e = Open(Edit());

        Press(e.Palette, Key.Tab);
        FocusedTile(e.Palette)!.Entry.IsSeparator.Should().BeTrue("Tab goes from the actions to the layout tiles");
        Press(e.Palette, Key.Tab);
        Focused(e.Palette).Should().BeOfType<CheckBox>("then to Show labels");
        e.Palette.Close();
    }

    // ---- the toolbar being edited ----

    [AvaloniaFact]
    public void Strip_ATileFocusedFromTheKeyboard_IsChosen_AndShowsTheRing()
    {
        var e = Open(Edit());

        FocusStripTile(e, 2);

        e.Editor.Chosen.Should().Be(2);
        e.Strip.TileAt(2)!.IsChosen.Should().BeTrue();
        e.Strip.TileAt(2)!.ShowsRing.Should().BeTrue();
        e.Strip.TileAt(0)!.ShowsRing.Should().BeFalse();
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void TheRing_IsDrawnInsideTheTile_SoItIsClippedWithIt()
    {
        // An adorner ring isn't clipped by the palette's scrolling tiles, and was drawn over the heading above them.
        var e = Open(Edit());
        FocusStripTile(e, 2);
        var tile = e.Strip.TileAt(2)!;

        Avalonia.Controls.Primitives.AdornerLayer.GetAdorner(tile).Should().BeNull();
        var ring = tile.GetVisualDescendants().OfType<Border>().Single(b => b.BorderThickness == new Avalonia.Thickness(2));
        ring.IsVisible.Should().BeTrue();
        var at = ring.TranslatePoint(default, tile)!.Value;
        at.X.Should().BeGreaterThanOrEqualTo(0);
        at.Y.Should().BeGreaterThanOrEqualTo(0);
        (at.Y + ring.Bounds.Height).Should().BeLessThanOrEqualTo(tile.Bounds.Height);

        e.Strip.TileAt(0)!.Focus(NavigationMethod.Pointer);
        e.Editor.Chosen = 0;
        Dispatcher.UIThread.RunJobs();
        ring.IsVisible.Should().BeFalse("the ring follows the chosen tile");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void TheStatusLine_ShrinksTheTiles_WithoutPushingThemOverTheHeading()
    {
        // The status line shows after the window has its size. With a least height on the tiles, they overflowed
        // their slot and Avalonia centred them, over the "Actions" heading (seen on Windows).
        var e = Open(Edit());
        e.Palette.SizeToContent.Should().Be(SizeToContent.Manual, "the window keeps its size once open");
        var heading = e.Palette.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Actions");
        var tiles = e.Palette.GetVisualDescendants().OfType<ScrollViewer>().Single();
        var before = tiles.Bounds.Height;

        e.Palette.Announce("Took Shell off the toolbar.");
        Dispatcher.UIThread.RunJobs();
        e.Palette.UpdateLayout();

        tiles.Bounds.Height.Should().BeLessThan(before, "the tiles give the status line its room");
        tiles.Bounds.Top.Should().BeGreaterThanOrEqualTo(heading.Bounds.Bottom + heading.Margin.Bottom);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void TheHint_NamesTheAltKey_AsThePlatformDoes()
    {
        var e = Open(Edit());

        var hint = e.Palette.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("Drag a tile", StringComparison.Ordinal) == true);

        hint.Text.Should().Contain(OperatingSystem.IsMacOS() ? "Option (⌥) with an arrow" : "Alt with an arrow");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Strip_ArrowKeys_GoBetweenTiles_AndChooseThem()
    {
        var e = Open(Edit());
        FocusStripTile(e, 0);

        Press(e.Main, Key.Right);
        Press(e.Main, Key.Right);
        e.Editor.Chosen.Should().Be(2);
        FocusedTile(e.Main).Should().BeSameAs(e.Strip.TileAt(2));

        Press(e.Main, Key.End);
        e.Editor.Chosen.Should().Be(4);
        Press(e.Main, Key.Left);
        e.Editor.Chosen.Should().Be(3);
        Press(e.Main, Key.Home);
        e.Editor.Chosen.Should().Be(0);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Strip_AltArrows_MoveTheTile_AndKeepTheKeysOnIt()
    {
        var e = Open(Edit());
        FocusStripTile(e, 2);

        Press(e.Main, Key.Right, RawInputModifiers.Alt);

        e.Editor.ToItems().Should().Equal("action.connection.new", Sep, Spacer, "action.macros.manage", "action.app.exit");
        e.Editor.Chosen.Should().Be(3);
        FocusedTile(e.Main)!.Entry.Id.Should().Be("action.macros.manage");
        e.Palette.Status.Should().Be("Moved Macros to 4 of 5.");

        Press(e.Main, Key.Left, RawInputModifiers.Alt);
        Press(e.Main, Key.Up, RawInputModifiers.Alt);
        e.Editor.ToItems().Should().Equal("action.connection.new", "action.macros.manage", Sep, Spacer, "action.app.exit");
        FocusedTile(e.Main)!.Entry.Id.Should().Be("action.macros.manage");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Strip_AltLeft_OnTheFirstTile_LeavesItAndSaysSo()
    {
        var e = Open(Edit());
        FocusStripTile(e, 0);

        Press(e.Main, Key.Left, RawInputModifiers.Alt);

        e.Editor.ToItems().Should().Equal(Items);
        e.Palette.Status.Should().EndWith("is first already.");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Strip_DeleteAndBackspace_TakeTheTileOff_AndTheKeysGoToTheNext()
    {
        var e = Open(Edit());
        FocusStripTile(e, 2);

        Press(e.Main, Key.Delete);

        e.Editor.ToItems().Should().Equal("action.connection.new", Sep, Spacer, "action.app.exit");
        e.Editor.Available.Should().Contain(a => a.Id == "action.macros.manage");
        e.Palette.Status.Should().Be("Took Macros off the toolbar.");
        FocusedTile(e.Main)!.Entry.Id.Should().Be(Spacer);

        Press(e.Main, Key.Back);
        e.Editor.ToItems().Should().Equal("action.connection.new", Sep, "action.app.exit");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Strip_DeletingTheLastTile_SendsTheKeysToThePalette()
    {
        var e = Open(Edit(["action.app.exit"]));
        FocusStripTile(e, 0);

        Press(e.Main, Key.Delete);

        e.Editor.Current.Should().BeEmpty();
        FocusedTile(e.Palette).Should().NotBeNull();
        e.Palette.Close();
    }

    // ---- between the two ----

    [AvaloniaFact]
    public void F6_GoesFromThePaletteToTheChosenButton_AndBack()
    {
        var e = Open(Edit());
        e.Editor.Chosen = 2;

        Press(e.Palette, Key.F6);
        FocusedTile(e.Main).Should().BeSameAs(e.Strip.TileAt(2));

        Press(e.Main, Key.F6);
        FocusedTile(e.Palette)!.Entry.Should().Be(e.Editor.Available[0]);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void F6_ToTheToolbar_GoesToTheChosenButton_NotTheOneThatLastHadTheKeys()
    {
        // Adding from the palette chooses the new button, while the main window still remembers the tile the keys
        // left. On Windows its activation gave that tile the keys back, and Backspace took the wrong one off.
        var e = Open(Edit());
        FocusStripTile(e, 1);
        e.Palette.Activate();
        e.Palette.FocusTiles();
        Dispatcher.UIThread.RunJobs();
        Press(e.Palette, Key.Enter);
        var added = e.Editor.Chosen;
        added.Should().Be(2);

        // What Windows does as F6 activates the main window, before the keys reach the chosen button: the tile the
        // window remembers gets them back.
        var remembered = e.Strip.TileAt(1)!;
        e.Main.Activated += (_, _) => remembered.Focus(NavigationMethod.Unspecified);

        Press(e.Palette, Key.F6);

        FocusedTile(e.Main).Should().BeSameAs(e.Strip.TileAt(added));
        e.Editor.Chosen.Should().Be(added);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void F6_BackToThePalette_ShowsTheRing_WhenActivatingGaveTheTileTheKeysAlready()
    {
        // On Windows, activating the palette gives its tile the keys back, without a ring, before F6's own focus
        // arrives; focusing it again changed nothing, so the keys were on a tile that didn't show it.
        var e = Open(Edit());
        var tile = PaletteActionTiles(e.Palette)[0];
        tile.Focus(NavigationMethod.Unspecified);
        Dispatcher.UIThread.RunJobs();
        tile.ShowsRing.Should().BeFalse();

        e.Palette.FocusTiles();
        Dispatcher.UIThread.RunJobs();

        FocusedTile(e.Palette).Should().BeSameAs(tile);
        tile.ShowsRing.Should().BeTrue();
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void Escape_OnTheToolbar_GoesBackToThePalette_AndKeepsTheChanges()
    {
        var e = Open(Edit());
        Press(e.Palette, Key.Right);
        var left = FocusedTile(e.Palette)!.Entry;
        Press(e.Palette, Key.F6);
        Press(e.Main, Key.Delete);
        var changed = e.Editor.Current.ToList();

        Press(e.Main, Key.Escape);

        e.Palette.IsVisible.Should().BeTrue();
        FocusedTile(e.Palette)!.Entry.Should().Be(left);
        e.Editor.Current.Should().Equal(changed);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void F6_BackFromTheToolbar_ReturnsToTheTileTheKeysLeft()
    {
        var e = Open(Edit());
        Press(e.Palette, Key.Right);
        Press(e.Palette, Key.Right);
        var left = FocusedTile(e.Palette)!.Entry;

        Press(e.Palette, Key.F6);
        Press(e.Main, Key.F6);

        FocusedTile(e.Palette)!.Entry.Should().Be(left);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void F6_BackFromTheToolbar_GoesToTheFirstTile_WhenTheOneTheKeysLeftIsGone()
    {
        var e = Open(Edit());
        Press(e.Palette, Key.Right);
        var left = FocusedTile(e.Palette)!.Entry;
        Press(e.Palette, Key.F6);
        e.Editor.AddAt(left, 0);
        Dispatcher.UIThread.RunJobs();

        Press(e.Main, Key.F6);

        FocusedTile(e.Palette)!.Entry.Should().Be(e.Editor.Available[0]);
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void F6_WithNothingChosen_GoesToTheFirstButton()
    {
        var e = Open(Edit());

        Press(e.Palette, Key.F6);

        e.Editor.Chosen.Should().Be(0);
        FocusedTile(e.Main).Should().BeSameAs(e.Strip.TileAt(0));
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void ChooseOnTheToolbar_ThenAddFromThePalette_GoesAfterIt()
    {
        var e = Open(Edit());
        FocusStripTile(e, 0);
        Press(e.Main, Key.F6);
        var entry = FocusedTile(e.Palette)!.Entry;

        Press(e.Palette, Key.Enter);

        e.Editor.ToItems().Should().Equal(["action.connection.new", entry.Id, .. Items[1..]]);
        e.Strip.TileAt(1)!.IsChosen.Should().BeTrue("the added button is chosen, so the next goes after it");
        e.Palette.Close();
    }

    [AvaloniaFact]
    public void SftpToolbar_TakesTheSameKeys()
    {
        var e = Open(EditSftp());
        var before = e.Editor.ToItems().ToList();
        FocusStripTile(e, 0);

        Press(e.Main, Key.Right, RawInputModifiers.Alt);

        e.Editor.ToItems().Should().Equal([before[1], before[0], .. before[2..]]);
        FocusedTile(e.Main)!.Entry.Id.Should().Be(before[0]);
        e.Palette.Close();
    }

    // ---- what screen readers see ----

    [AvaloniaFact]
    public void Tiles_AreListItems_NamedAfterTheirAction_WithTheirPlace()
    {
        var e = Open(Edit());
        Dispatcher.UIThread.RunJobs();

        var tile = e.Strip.TileAt(2)!;
        var peer = ControlAutomationPeer.CreatePeerForElement(tile);
        peer.GetAutomationControlType().Should().Be(AutomationControlType.ListItem);
        peer.GetName().Should().Be("Macros");
        peer.GetHelpText().Should().Be(_registry.Actions.Single(a => a.Id == "action.macros.manage").ToolTip,
            "screen readers read what the action does, not its ID");
        peer.IsKeyboardFocusable().Should().BeTrue();
        AutomationProperties.GetPositionInSet(tile).Should().Be(3);
        AutomationProperties.GetSizeOfSet(tile).Should().Be(5);

        var paletteTile = PaletteActionTiles(e.Palette)[1];
        ControlAutomationPeer.CreatePeerForElement(paletteTile).GetAutomationControlType().Should().Be(AutomationControlType.ListItem);
        AutomationProperties.GetPositionInSet(paletteTile).Should().Be(2);
        AutomationProperties.GetSizeOfSet(paletteTile).Should().Be(e.Editor.Available.Count);
        e.Palette.Close();
    }
}
