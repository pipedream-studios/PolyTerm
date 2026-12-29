using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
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
/// Covers editing a toolbar by dragging (issues #473 and #475): the tiles that stand in for the buttons
/// (<see cref="ToolbarEditStrip"/>), on the main toolbar and the SFTP one, the palette window
/// (<see cref="ToolbarPaletteWindow"/>), and <see cref="MainToolbar.BeginEdit"/>. The drags themselves need a real pointer and a platform drag session, which
/// the headless platform has not, so these call what a drop does, and the gestures are tried by hand.
/// </summary>
public sealed class ToolbarEditStripTests : IDisposable
{
    private const string Sep = ToolbarLayout.Separator;
    private const string Spacer = ToolbarLayout.Spacer;
    private static readonly string[] Items = ["action.connection.new", Sep, "action.macros.manage", Spacer, "action.app.exit"];

    private readonly ActionTestHost _host = new();
    private readonly ActionRegistry _registry;

    public ToolbarEditStripTests() => _registry = new ActionRegistry(ActionTestHost.MakeViewModel(), _host.Handlers);

    public void Dispose()
    {
        _host.Dispose();
        IconLibrary.Use(null);
    }

    private ToolbarEditor Edit(string[]? items = null) =>
        new(_registry, items ?? Items, ToolbarOptions.Default, ToolbarLayout.DefaultMain);

    private static Window Show(Control content)
    {
        var window = new Window { Width = 1200, Height = 300 };
        // The test app has no control theme, and without one an ItemsControl builds nothing. It has to be there
        // before the content is.
        window.Styles.Add(new FluentTheme());
        window.Content = content;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    /// <summary>
    /// Shows the palette with a control theme. It builds its content in its constructor, before a theme can be
    /// added, so the content is put in again after it.
    /// </summary>
    private static void ShowPalette(ToolbarPaletteWindow palette)
    {
        palette.Styles.Add(new FluentTheme());
        var content = palette.Content;
        palette.Content = null;
        palette.Content = content;
        palette.Show();
        Dispatcher.UIThread.RunJobs();
    }

    private static List<Control> Tiles(Visual root) =>
        root.GetVisualDescendants().OfType<Control>()
            .Where(c => AutomationProperties.GetAutomationId(c)?.StartsWith("ToolbarTile.", StringComparison.Ordinal) == true)
            .ToList();

    private static string[] TileIds(Visual root) =>
        Tiles(root).Select(t => AutomationProperties.GetAutomationId(t)!["ToolbarTile.".Length..]).ToArray();

    /// <summary>Where the strip puts the gap before the tile at <paramref name="index"/>: the x of that tile's left edge, which is where a drop on its left half goes.</summary>
    private static double LeftOf(ToolbarEditStrip strip, Control tile) =>
        tile.TranslatePoint(new Avalonia.Point(0, 0), strip.GetVisualDescendants().OfType<Grid>().First())!.Value.X;

    // ---- MainToolbar edit mode ----

    [AvaloniaFact]
    public void BeginEdit_HidesTheButtons_AndShowsATileForEachItem()
    {
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(_registry, Items));
        var window = Show(toolbar);
        window.GetVisualDescendants().OfType<Button>().Should().Contain(b => b.IsEffectivelyVisible);

        toolbar.BeginEdit(Edit());
        Dispatcher.UIThread.RunJobs();

        toolbar.IsEditing.Should().BeTrue();
        window.GetVisualDescendants().OfType<Button>().Should().OnlyContain(b => !b.IsEffectivelyVisible);
        TileIds(toolbar).Should().Equal(Items.Select(i => i));
    }

    [AvaloniaFact]
    public void EndEdit_BringsTheButtonsBack_AndRemovesTheTiles()
    {
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(_registry, Items));
        var window = Show(toolbar);
        toolbar.BeginEdit(Edit());
        Dispatcher.UIThread.RunJobs();

        toolbar.EndEdit();
        Dispatcher.UIThread.RunJobs();

        toolbar.IsEditing.Should().BeFalse();
        Tiles(toolbar).Should().BeEmpty();
        window.GetVisualDescendants().OfType<Button>().Should().Contain(b => b.IsEffectivelyVisible);
    }

    [AvaloniaFact]
    public void BeginEdit_WhileEditing_StartsOver_WithOneStrip()
    {
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(_registry, Items));
        Show(toolbar);

        toolbar.BeginEdit(Edit());
        toolbar.BeginEdit(Edit(["action.app.exit"]));
        Dispatcher.UIThread.RunJobs();

        TileIds(toolbar).Should().Equal("action.app.exit");
    }

    // ---- the tiles ----

    [AvaloniaFact]
    public void TheStrip_ShowsATilePerItem_InOrder_AndFollowsTheEditor()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        TileIds(strip).Should().Equal(Items);

        editor.AddAt(editor.Available.Single(e => e.Id == "action.broadcast.toggle"), 1);
        Dispatcher.UIThread.RunJobs();

        TileIds(strip).Should().Equal("action.connection.new", "action.broadcast.toggle", Sep, "action.macros.manage", Spacer, "action.app.exit");
    }

    [AvaloniaFact]
    public void ATile_HasItsLabelAsItsName()
    {
        var strip = new ToolbarEditStrip(Edit());
        Show(strip);

        var tile = Tiles(strip).Single(t => AutomationProperties.GetAutomationId(t) == "ToolbarTile.action.macros.manage");

        AutomationProperties.GetName(tile).Should().Be(Edit().Current[2].Title);
    }

    [AvaloniaFact]
    public void TheTiles_FollowShowLabelsAndIconSize_AsTheLiveButtonsDo()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var tile = () => Tiles(strip).Single(t => AutomationProperties.GetAutomationId(t) == "ToolbarTile.action.macros.manage");
        var icon = () => tile().GetVisualDescendants().OfType<IconPresenter>().Single();
        // The icon's glyph is a TextBlock too, so the label is the one that says the action's name.
        var label = () => tile().GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == AutomationProperties.GetName(tile()));
        icon().Size.Should().Be(22);
        label().IsVisible.Should().BeTrue();

        editor.IconSize = ToolbarIconSize.Large;
        editor.ShowLabels = false;
        Dispatcher.UIThread.RunJobs();

        icon().Size.Should().Be(30);
        label().IsVisible.Should().BeFalse();
        ((Border)tile()).MinWidth.Should().Be(0, "a tile with no label needn't be as wide");

        editor.IconSize = ToolbarIconSize.Small;
        editor.ShowLabels = true;
        Dispatcher.UIThread.RunJobs();

        icon().Size.Should().Be(16);
        label().IsVisible.Should().BeTrue();
        ((Border)tile()).MinWidth.Should().Be(48, "small icons take less room round them");
    }

    [AvaloniaFact]
    public void TheSeparatorAndSpacerTiles_AreTheSame_WhateverTheLabelsAndIconSize()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var widths = () => Tiles(strip)
            .Where(t => AutomationProperties.GetAutomationId(t) is "ToolbarTile.separator" or "ToolbarTile.spacer")
            .Select(t => ((Border)t).Width).ToArray();
        var before = widths();

        editor.IconSize = ToolbarIconSize.Large;
        editor.ShowLabels = false;
        Dispatcher.UIThread.RunJobs();

        widths().Should().Equal(before);
    }

    [AvaloniaFact]
    public void TheTiles_FollowTheSpacing_AsTheLiveButtonsDo()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var tile = () => (Border)Tile(strip, "action.macros.manage");
        var separator = () => (Border)Tiles(strip).First(t => AutomationProperties.GetAutomationId(t) == $"ToolbarTile.{Sep}");
        var normal = (tile().Bounds.Width, separator().Width);
        tile().Padding.Should().Be(new Thickness(9, 5), "Normal spacing is the room the buttons have always had");
        separator().Width.Should().Be(15);

        foreach (var (spacing, smaller) in new[] { (ToolbarSpacing.Compact, true), (ToolbarSpacing.Roomy, false) })
        {
            editor.Spacing = spacing;
            Dispatcher.UIThread.RunJobs();

            tile().Padding.Should().Be(ToolbarMetrics.RibbonPadding(editor.Options), spacing.ToString());
            tile().MinWidth.Should().Be(ToolbarMetrics.RibbonMinWidth(editor.Options));
            if (smaller)
            {
                tile().Bounds.Width.Should().BeLessThan(normal.Item1);
                separator().Width.Should().BeLessThan(normal.Item2);
            }
            else
            {
                tile().Bounds.Width.Should().BeGreaterThan(normal.Item1);
                separator().Width.Should().BeGreaterThan(normal.Item2);
            }
        }
    }

    [AvaloniaFact]
    public void SftpTiles_FollowTheSpacing_AsTheSftpButtonsDo()
    {
        var editor = EditSftp(["action.sftp.up", Sep, "action.sftp.download", Spacer, "action.sftp.upload"]);
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var tile = () => (Border)Tile(strip, "action.sftp.download");
        var separator = () => (Border)Tile(strip, Sep);
        tile().Padding.Should().Be(new Thickness(6, 3));
        tile().Margin.Should().Be(new Thickness(1, 0), "half of the 2 point gap between two buttons");
        separator().Width.Should().Be(11);
        var normal = tile().Bounds.Width;

        editor.Spacing = ToolbarSpacing.Roomy;
        Dispatcher.UIThread.RunJobs();

        tile().Padding.Should().Be(new Thickness(10, 3), "only the sides grow");
        tile().Margin.Should().Be(new Thickness(2, 0));
        tile().Bounds.Width.Should().BeGreaterThan(normal);
        tile().Bounds.Height.Should().Be(ToolbarDrag.SftpHeight, "the tiles stay as tall as the path box");
        separator().Width.Should().Be(15);

        editor.Spacing = ToolbarSpacing.Compact;
        Dispatcher.UIThread.RunJobs();

        tile().Margin.Should().Be(new Thickness(0.5, 0), "Compact still keeps a point between buttons");
        tile().Bounds.Width.Should().BeLessThan(normal);
        separator().Width.Should().Be(7);
    }

    [AvaloniaFact]
    public void SmallIcons_TakeLessRoomRoundThem_OnTheTilesAsOnTheToolbar()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var tile = () => (Border)Tiles(strip).Single(t => AutomationProperties.GetAutomationId(t) == "ToolbarTile.action.macros.manage");
        var normal = tile().Bounds.Width;

        editor.IconSize = ToolbarIconSize.Small;
        Dispatcher.UIThread.RunJobs();

        tile().MinWidth.Should().Be(48);
        tile().Bounds.Width.Should().BeLessThan(normal);
    }

    [AvaloniaFact]
    public void TheStrip_GetsShorter_WithSmallIconsAndNoLabels_SoTheLinesDontHoldItUp()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        // In a vertical stack the strip is as tall as its tiles, as it is on the toolbar, and not as tall as the window.
        Show(new StackPanel { Children = { strip } });
        var height = () => strip.GetVisualDescendants().OfType<Grid>().First().Bounds.Height;
        var normal = height();

        editor.IconSize = ToolbarIconSize.Small;
        editor.ShowLabels = false;
        Dispatcher.UIThread.RunJobs();

        height().Should().BeLessThan(normal);
        height().Should().BeLessThan(40, "16 point icons with their padding, and not a fixed height for the lines");
    }

    // ---- drops on the strip ----

    [AvaloniaFact]
    public void GapAt_IsTheGapNearestThePointer()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var tiles = Tiles(strip);

        strip.GapAt(LeftOf(strip, tiles[0]) + 1).Gap.Should().Be(0);
        strip.GapAt(LeftOf(strip, tiles[2]) + 1).Gap.Should().Be(2);
        strip.GapAt(LeftOf(strip, tiles[2]) + tiles[2].Bounds.Width - 1).Gap.Should().Be(3);
        strip.GapAt(100000).Gap.Should().Be(Items.Length);
        strip.GapAt(100000).X.Should().BeGreaterThan(LeftOf(strip, tiles[^1]));
    }

    [AvaloniaFact]
    public void DroppingAnAction_PutsItWhereItWasDropped()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var wanted = editor.Available.Single(e => e.Id == "action.broadcast.toggle");
        var macros = Tiles(strip)[2];

        strip.Drop(new ToolbarDrag.Source(wanted, -1), LeftOf(strip, macros) + 1);

        editor.ToItems().Should().Equal("action.connection.new", Sep, "action.broadcast.toggle", "action.macros.manage", Spacer, "action.app.exit");
        editor.Available.Should().NotContain(wanted);
    }

    [AvaloniaFact]
    public void DroppingAnAction_OnTheFarLeftOrRight_PutsItFirstOrLast()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var one = editor.Available[0];
        var two = editor.Available[1];

        strip.Drop(new ToolbarDrag.Source(one, -1), 0);
        strip.Drop(new ToolbarDrag.Source(two, -1), 100000);

        editor.Current[0].Should().Be(one);
        editor.Current[^1].Should().Be(two);
    }

    [AvaloniaFact]
    public void DroppingATileOfTheStrip_MovesIt()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);

        // "New" (item 0) dropped on the left half of the Exit tile (item 4): it goes before Exit.
        strip.Drop(new ToolbarDrag.Source(editor.Current[0], 0), LeftOf(strip, Tiles(strip)[4]) + 1);

        editor.ToItems().Should().Equal(Sep, "action.macros.manage", Spacer, "action.connection.new", "action.app.exit");
    }

    [AvaloniaFact]
    public void DroppingASeparator_AddsAnother_AndTheSpacerOnlyWhenThereIsNone()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var paletteSpacer = new ToolbarDrag.Source(editor.SpacerEntry, -1);
        var paletteSeparator = new ToolbarDrag.Source(ToolbarEditor.SeparatorEntry, -1);

        strip.CanDrop(paletteSpacer).Should().BeFalse("the toolbar has a spacer already");
        strip.Drop(paletteSpacer, 0);
        strip.Drop(paletteSeparator, 0);

        editor.ToItems().Should().Equal([Sep, .. Items]);

        editor.Remove(Array.IndexOf(editor.ToItems().ToArray(), Spacer));
        strip.CanDrop(paletteSpacer).Should().BeTrue();
    }

    [AvaloniaFact]
    public void TheSpacerThatIsOnTheStrip_CanBeMoved()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var spacerIndex = Array.IndexOf(Items, Spacer);

        strip.CanDrop(new ToolbarDrag.Source(editor.Current[spacerIndex], spacerIndex)).Should().BeTrue();
        strip.Drop(new ToolbarDrag.Source(editor.Current[spacerIndex], spacerIndex), 0);

        editor.Current[0].IsSpacer.Should().BeTrue();
        editor.ToItems().Should().HaveCount(Items.Length);
    }

    [AvaloniaFact]
    public void DroppingAnActionThatIsOnTheToolbarAlready_DoesNothing()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var stale = new ToolbarEntry("action.connection.new", "New", "x");

        strip.Drop(new ToolbarDrag.Source(stale, -1), 0);

        editor.ToItems().Should().Equal(Items);
    }

    // ---- the groups ----

    [AvaloniaFact]
    public void TheStrip_DrawsADashedOutlineRoundEachGroup_WithTheSpacerBetween()
    {
        var editor = Edit();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);

        var boxes = strip.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().ToList();

        boxes.Should().HaveCount(2);
        boxes.Should().OnlyContain(b => b.StrokeDashArray != null && b.StrokeDashArray.Count > 0);
        Canvas.GetLeft(boxes[1]).Should().BeGreaterThan(Canvas.GetLeft(boxes[0]) + boxes[0].Width);

        editor.Remove(Array.IndexOf(Items, Spacer));
        Dispatcher.UIThread.RunJobs();

        strip.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().Should().HaveCount(1);
    }

    [AvaloniaFact]
    public void AnEmptyToolbar_StillHasAnOutlineToDropOnto()
    {
        var strip = new ToolbarEditStrip(Edit([]));
        Show(strip);

        strip.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().Should().ContainSingle();
    }

    // ---- the SFTP toolbar (issue #475) ----

    private ToolbarEditor EditSftp(string[]? items = null, ToolbarOptions? options = null) =>
        new(_registry, items ?? [.. ToolbarLayout.DefaultSftp], options ?? ToolbarOptions.Default, ToolbarLayout.DefaultSftp,
            ToolbarLayoutStore.Sftp);

    private static Control Tile(Visual root, string id) =>
        Tiles(root).Single(t => AutomationProperties.GetAutomationId(t) == $"ToolbarTile.{id}");

    /// <summary>The palette's drop-down with this accessible name: "Icon size" or "Spacing".</summary>
    private static ComboBox Combo(Visual palette, string name) =>
        palette.GetVisualDescendants().OfType<ComboBox>().Single(c => AutomationProperties.GetName(c) == name);

    /// <summary>Whether the tile shows its icon and its label, as an SFTP button would.</summary>
    private static (bool Icon, bool Text) Shown(Control tile)
    {
        var row = tile.GetVisualDescendants().OfType<StackPanel>().First();
        return (row.Children.OfType<IconPresenter>().Single().IsVisible, row.Children.OfType<TextBlock>().Single().IsVisible);
    }

    [AvaloniaFact]
    public void SftpTiles_LookLikeTheSftpButtons_IconOrTextAsEachActionHasIt()
    {
        var strip = new ToolbarEditStrip(EditSftp());
        Show(strip);

        Shown(Tile(strip, "action.sftp.up")).Should().Be((true, false), "Up is an icon");
        Shown(Tile(strip, "action.sftp.edit")).Should().Be((false, true), "Edit is text");
        Shown(Tile(strip, "action.sftp.download")).Should().Be((true, true), "Download is both");
        Tiles(strip).Should().OnlyContain(t => t.Bounds.Height == ToolbarDrag.SftpHeight, "the tiles are as tall as the buttons");
        Tile(strip, "action.sftp.up").GetVisualDescendants().OfType<IconPresenter>().Single().Size.Should().Be(16);
    }

    [AvaloniaFact]
    public void SftpTiles_FollowShowLabelsAndIconSize_AsTheSftpButtonsDo()
    {
        var editor = EditSftp();
        var strip = new ToolbarEditStrip(editor);
        Show(strip);

        editor.ShowLabels = false;
        editor.IconSize = ToolbarIconSize.Large;
        Dispatcher.UIThread.RunJobs();

        Shown(Tile(strip, "action.sftp.edit")).Should().Be((true, false), "with no labels every button is its icon");
        Shown(Tile(strip, "action.sftp.download")).Should().Be((true, false));
        Tile(strip, "action.sftp.edit").GetVisualDescendants().OfType<IconPresenter>().Single().Size.Should().Be(22);

        editor.IconSize = ToolbarIconSize.Small;
        Dispatcher.UIThread.RunJobs();

        Tile(strip, "action.sftp.edit").GetVisualDescendants().OfType<IconPresenter>().Single().Size.Should().Be(13);
    }

    [AvaloniaFact]
    public void TheSftpStrip_FillsTheBar_WithThePathBoxTileBetweenTheGroups()
    {
        var strip = new ToolbarEditStrip(EditSftp());
        Show(strip);
        var content = strip.GetVisualDescendants().OfType<Grid>().First();
        var path = Tile(strip, Spacer);
        var right = (Control)Tile(strip, "action.sftp.upload");
        var rightEdge = LeftOf(strip, right) + right.Bounds.Width;

        content.Bounds.Width.Should().BeApproximately(strip.Bounds.Width, 1, "it takes the bar's width");
        path.Bounds.Width.Should().BeGreaterThan(ToolbarDrag.SftpPathBoxMinWidth + 50, "the path box takes the room the buttons leave");
        rightEdge.Should().BeApproximately(content.Bounds.Width, 2, "what follows the spacer sits on the right");
        AutomationProperties.GetName(path).Should().Be("Path box");
    }

    [AvaloniaFact]
    public void TheSftpStrip_WithNoSpacer_PutsEveryTileOnTheLeft()
    {
        var strip = new ToolbarEditStrip(EditSftp(["action.sftp.up", "action.sftp.refresh"]));
        Show(strip);
        var refresh = Tile(strip, "action.sftp.refresh");

        (LeftOf(strip, refresh) + refresh.Bounds.Width).Should().BeLessThan(200);
        strip.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().Should().ContainSingle();
    }

    [AvaloniaFact]
    public void TheSftpStrip_HasTwoOutlines_WithThePathBoxBetween()
    {
        var strip = new ToolbarEditStrip(EditSftp());
        Show(strip);
        var boxes = strip.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().ToList();
        var path = Tile(strip, Spacer);

        boxes.Should().HaveCount(2);
        (Canvas.GetLeft(boxes[0]) + boxes[0].Width).Should().BeLessThanOrEqualTo(LeftOf(strip, path) + 1);
        Canvas.GetLeft(boxes[1]).Should().BeGreaterThanOrEqualTo(LeftOf(strip, path) + path.Bounds.Width - 1);
    }

    [AvaloniaFact]
    public void DroppingOnTheSftpStrip_GoesBesideThePathBox_BySide()
    {
        var editor = EditSftp(["action.sftp.up", Spacer, "action.sftp.upload"]);
        var strip = new ToolbarEditStrip(editor);
        Show(strip);
        var path = Tile(strip, Spacer);
        var refresh = editor.Available.Single(e => e.Id == "action.sftp.refresh");
        var delete = editor.Available.Single(e => e.Id == "action.sftp.delete");

        strip.Drop(new ToolbarDrag.Source(refresh, -1), LeftOf(strip, path) + 10);
        path = Tile(strip, Spacer);
        strip.Drop(new ToolbarDrag.Source(delete, -1), LeftOf(strip, path) + path.Bounds.Width - 10);

        editor.ToItems().Should().Equal("action.sftp.up", "action.sftp.refresh", Spacer, "action.sftp.delete", "action.sftp.upload");
    }

    [AvaloniaFact]
    public void TheSftpPalette_SaysWhichToolbarItEdits()
    {
        var palette = new ToolbarPaletteWindow(EditSftp());
        ShowPalette(palette);

        palette.Title.Should().Be("Edit SFTP Toolbar");
        palette.GetVisualDescendants().OfType<CheckBox>().Single().Content.Should().Be("Show _labels beside the icons");
        TileIds(palette).Should().Contain([Sep, Spacer]);
        palette.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Should().Contain(["Actions", "Layout"]);
        AutomationProperties.GetName(Tile(palette, Spacer)).Should().Be("Path box", "the spacer is offered as the path box");
        palette.Close();
    }

    [AvaloniaFact]
    public void ThePalette_IsAsWideAsItsControls_AndTheButtonsEndWhereTheRowAboveThemDoes()
    {
        var palette = new ToolbarPaletteWindow(EditSftp());
        ShowPalette(palette);
        // Spacing is the last box in the look row (issue #478).
        var last = Combo(palette, "Spacing");
        var reset = palette.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reset to _default");
        double Right(Control c) => c.TranslatePoint(new Avalonia.Point(c.Bounds.Width, 0), palette)!.Value.X;

        Right(reset).Should().BeApproximately(Right(last), 1, "the buttons line up with the look row, with no space past it");
        palette.ClientSize.Width.Should().BeApproximately(Right(last) + 16, 1, "the window is as wide as that row and its margin");
        palette.SizeToContent.Should().Be(SizeToContent.Manual, "it keeps its size once open, so it doesn't jump while dragging");
        palette.Close();
    }

    [AvaloniaFact]
    public void ThePalette_SaysSoWhenEveryActionIsOnTheToolbar()
    {
        var editor = EditSftp();
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);
        TextBlock AllOn() => palette.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Every action is on the toolbar.");
        AllOn().IsVisible.Should().BeTrue("the built-in SFTP layout has every action");

        palette.Drop(new ToolbarDrag.Source(editor.Current[0], 0));

        AllOn().IsVisible.Should().BeFalse();
        palette.Close();
    }

    [AvaloniaFact]
    public void ThePathBox_DraggedOffTheSftpToolbar_IsOfferedAgain_AndFadesOnceItIsBack()
    {
        var editor = EditSftp();
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);
        var spacer = Array.IndexOf([.. ToolbarLayout.DefaultSftp], Spacer);
        Tile(palette, Spacer).Opacity.Should().BeLessThan(1, "the toolbar has its path box");

        palette.Drop(new ToolbarDrag.Source(editor.Current[spacer], spacer));
        Dispatcher.UIThread.RunJobs();

        editor.ToItems().Should().NotContain(Spacer);
        Tile(palette, Spacer).Opacity.Should().Be(1, "it can be dragged back on");

        editor.AddSpacerAt(0);
        Tile(palette, Spacer).Opacity.Should().BeLessThan(1);
        palette.Close();
    }

    // ---- the palette ----

    [AvaloniaFact]
    public void ThePalette_HasATileForEachAvailableAction_AndForASeparatorAndTheSpacer()
    {
        var editor = Edit();
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);

        var ids = TileIds(palette);

        ids.Should().Contain(editor.Available.Select(e => e.Id));
        ids.Should().Contain([Sep, Spacer]);
        ids.Should().NotContain("action.connection.new", "it is on the toolbar");
        palette.Close();
    }

    [AvaloniaFact]
    public void DroppingATileOfTheToolbarOnThePalette_TakesItOff_AndOffersItAgain()
    {
        var editor = Edit();
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);

        palette.Drop(new ToolbarDrag.Source(editor.Current[0], 0));
        Dispatcher.UIThread.RunJobs();

        editor.ToItems().Should().Equal(Sep, "action.macros.manage", Spacer, "action.app.exit");
        TileIds(palette).Should().Contain("action.connection.new");
        palette.Close();
    }

    [AvaloniaFact]
    public void DroppingATileOfThePaletteOnThePalette_ChangesNothing()
    {
        var editor = Edit();
        var palette = new ToolbarPaletteWindow(editor);
        var available = editor.Available.Count;

        palette.Drop(new ToolbarDrag.Source(editor.Available[0], -1));

        editor.ToItems().Should().Equal(Items);
        editor.Available.Should().HaveCount(available);
    }

    [AvaloniaFact]
    public void TheSpacerTile_FadesWhileTheToolbarHasASpacer_AndComesBackWithout()
    {
        var editor = Edit();
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);
        var tile = () => Tiles(palette).Single(t => AutomationProperties.GetAutomationId(t) == "ToolbarTile.spacer");
        tile().Opacity.Should().BeLessThan(1);

        editor.Remove(Array.IndexOf(Items, Spacer));

        tile().Opacity.Should().Be(1);
        palette.Close();
    }

    [AvaloniaFact]
    public void ThePalette_ShowsHowTheToolbarLooks_AndChangingItChangesTheEditor()
    {
        var editor = Edit();
        editor.ShowLabels = false;
        editor.IconSize = ToolbarIconSize.Large;
        editor.Spacing = ToolbarSpacing.Roomy;
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);
        var labels = palette.GetVisualDescendants().OfType<CheckBox>().Single();
        var size = Combo(palette, "Icon size");
        var spacing = Combo(palette, "Spacing");

        labels.IsChecked.Should().BeFalse();
        size.SelectedIndex.Should().Be((int)ToolbarIconSize.Large);
        spacing.SelectedItem.Should().Be("Roomy");

        labels.IsChecked = true;
        size.SelectedIndex = (int)ToolbarIconSize.Small;
        spacing.SelectedItem = "Compact";

        editor.ShowLabels.Should().BeTrue();
        editor.IconSize.Should().Be(ToolbarIconSize.Small);
        editor.Spacing.Should().Be(ToolbarSpacing.Compact);
        palette.Close();
    }

    [AvaloniaFact]
    public void ResetToDefault_PutsTheDefaultsBack_IncludingTheBoxes()
    {
        var editor = Edit(["action.app.exit"]);
        editor.ShowLabels = false;
        editor.IconSize = ToolbarIconSize.Large;
        editor.Spacing = ToolbarSpacing.Compact;
        var palette = new ToolbarPaletteWindow(editor);
        ShowPalette(palette);
        var labels = palette.GetVisualDescendants().OfType<CheckBox>().Single();
        var size = Combo(palette, "Icon size");
        var spacing = Combo(palette, "Spacing");

        palette.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Reset to _default")
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        editor.IsDefault.Should().BeTrue();
        labels.IsChecked.Should().BeTrue();
        size.SelectedIndex.Should().Be((int)ToolbarOptions.Default.IconSize);
        spacing.SelectedItem.Should().Be("Normal");
        palette.Close();
    }

    [AvaloniaTheory]
    [InlineData(ToolbarIconSize.Small, true)]
    [InlineData(ToolbarIconSize.Small, false)]
    [InlineData(ToolbarIconSize.Normal, true)]
    [InlineData(ToolbarIconSize.Normal, false)]
    [InlineData(ToolbarIconSize.Large, true)]
    [InlineData(ToolbarIconSize.Large, false)]
    public void EditTiles_HaveTheSameHeight_AndAlignedLabels_WhenEmojiAndDrawnIconsMix(ToolbarIconSize size, bool showLabels)
    {
        var lucide = IconLibrary.BuiltIn["lucide"];
        var partial = new IconSet("partial", "Partial",
            lucide.Icons.Where(kv => kv.Key != "action.multiview.toggle").ToDictionary(kv => kv.Key, kv => kv.Value));
        IconLibrary.Use(partial);

        var editor = Edit(["action.multiview.toggle", "action.broadcast.toggle"]);
        editor.IconSize = size;
        editor.ShowLabels = showLabels;
        var strip = new ToolbarEditStrip(editor);
        Show(strip);

        var multiview = Tile(strip, "action.multiview.toggle");
        var broadcast = Tile(strip, "action.broadcast.toggle");
        multiview.GetVisualDescendants().OfType<IconPresenter>().Single().Child.Should().BeOfType<TextBlock>();
        broadcast.GetVisualDescendants().OfType<IconPresenter>().Single().Child.Should().BeOfType<Viewbox>();
        multiview.Bounds.Height.Should().Be(broadcast.Bounds.Height);

        if (showLabels)
        {
            var mvLabel = multiview.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Multiview");
            var bcLabel = broadcast.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Broadcast");
            mvLabel.TranslatePoint(default, strip)!.Value.Y.Should().Be(bcLabel.TranslatePoint(default, strip)!.Value.Y);
        }
    }

    [AvaloniaFact]
    public void Done_Accepts_AndCancelAndClosingDoNot()
    {
        foreach (var (button, accepted) in new[] { ("Done", true), ("Cancel", false), (null, false) })
        {
            var palette = new ToolbarPaletteWindow(Edit());
            ShowPalette(palette);

            if (button is null)
                palette.Close();
            else
                palette.GetVisualDescendants().OfType<Button>().Single(b => (string?)b.Content == button)
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            palette.Accepted.Should().Be(accepted, $"for {button ?? "closing the window"}");
        }
    }
}
