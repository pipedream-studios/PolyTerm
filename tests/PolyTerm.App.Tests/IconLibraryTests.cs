using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.Engine;
using PolyTerm.Protocols.LocalShell;
using PolyTerm.Protocols.RdpFreerdp;
using PolyTerm.Protocols.Serial;
using PolyTerm.Protocols.Ssh;
using PolyTerm.Protocols.Telnet;
using PolyTerm.Protocols.Vnc;
using PolyTerm.Protocols.Web;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The built-in icon sets, fallback between sets, and <see cref="IconPresenter"/> (issue #450).</summary>
public sealed class IconLibraryTests : IDisposable
{
    private static readonly string[] s_nonActionIds =
        ["tree.folder", "tree.adhoc", "sftp.folder", "sftp.file", "vault.unlocked", "vault.locked", "vault.problem",
         "tab.working", "tab.blocked", "tab.done", "tab.error", "tab.idle"];

    public void Dispose() => IconLibrary.Use(null);

    private static void UseLucide() => IconLibrary.Use(IconLibrary.BuiltIn["lucide"]);

    private static IEnumerable<UiAction> Actions() =>
        new ActionRegistry(ActionTestHost.MakeViewModel(), new ActionTestHost().Handlers).Actions;

    /// <summary>Every protocol the app ships, found in the protocol assemblies so a new one can't be missed.</summary>
    private static List<IProtocolDescriptor> Protocols()
    {
        Type[] oneFromEachAssembly =
        [
            typeof(LocalShellDescriptor), typeof(RdpFreerdpProtocolDescriptor), typeof(SerialProtocolDescriptor),
            typeof(SshProtocolDescriptor), typeof(TelnetProtocolDescriptor), typeof(VncProtocolDescriptor),
            typeof(HttpProtocolDescriptor),
        ];
        // Id, Icon and IconId need nothing from a constructor, so none runs.
        return oneFromEachAssembly.SelectMany(t => t.Assembly.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && t.IsAssignableTo(typeof(IProtocolDescriptor)))
            .Select(t => (IProtocolDescriptor)RuntimeHelpers.GetUninitializedObject(t))
            .ToList();
    }

    private static IconSet MakeSet(params (string Id, string Glyph)[] icons) => new("mine", "Mine",
        icons.ToDictionary(i => i.Id, i => new IconDefinition([], i.Glyph, IconStyle.Default, 24)));

    private static (Window Window, IconPresenter Presenter) Show(string iconId, string fallback = "F")
    {
        var presenter = new IconPresenter { IconId = iconId, FallbackText = fallback };
        var window = new Window { Content = presenter };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, presenter);
    }

    private static string? GlyphOf(IconPresenter presenter) => (presenter.Child as TextBlock)?.Text;

    [AvaloniaTheory]
    [InlineData("lucide")]
    [InlineData("classic")]
    public void BuiltInSets_HaveEveryIcon_AndNothingElse(string setId)
    {
        var expected = Actions().Select(a => a.Id)
            .Concat(Protocols().Select(p => p.IconId))
            .Concat(s_nonActionIds)
            .ToList();

        expected.Should().Contain("protocol.ssh").And.Contain("protocol.local-shell");
        IconLibrary.BuiltIn[setId].Icons.Keys.Should().BeEquivalentTo(expected);
    }

    [AvaloniaFact]
    public void TheClassicSet_IsTodaysEmoji()
    {
        var classic = IconLibrary.BuiltIn["classic"];

        foreach (var action in Actions())
            classic.Icons[action.Id].Glyph.Should().Be(action.Glyph, action.Id);
        foreach (var protocol in Protocols())
            classic.Icons[protocol.IconId].Glyph.Should().Be(protocol.Icon, protocol.Id);
    }

    [AvaloniaFact]
    public void TheClassicSet_IsTheDefault()
    {
        // What a new install looks like. Changing it changes what users are used to, so it takes a decision.
        IconLibrary.DefaultSetId.Should().Be("classic");
        IconLibrary.Current.Should().BeSameAs(IconLibrary.BuiltIn["classic"]);
    }

    [AvaloniaFact]
    public void TheLucideSet_IsAllOutlines() =>
        IconLibrary.BuiltIn["lucide"].Icons.Values.Should()
            .OnlyContain(i => i.Glyph == null && i.Style.Mode == IconDrawMode.Stroke);

    [AvaloniaFact]
    public void Resolve_TakesTheChosenSet_ThenTheDefault_ThenNothing()
    {
        IconLibrary.Use(MakeSet(("tree.folder", "mine")));

        IconLibrary.Resolve("tree.folder")!.Glyph.Should().Be("mine");
        IconLibrary.Resolve("sftp.file").Should().BeSameAs(IconLibrary.BuiltIn["classic"].Icons["sftp.file"]);
        IconLibrary.Resolve("action.nobody.knows").Should().BeNull();
        IconLibrary.Resolve(null).Should().BeNull();
    }

    [AvaloniaFact]
    public void Presenter_DrawsPaths_AtItsSize()
    {
        UseLucide();
        var (_, presenter) = Show("action.connection.new");

        var box = presenter.Child.Should().BeOfType<Viewbox>().Subject;
        box.Width.Should().Be(16);
        box.Height.Should().Be(16);
        presenter.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Should().HaveCount(2);
    }

    [AvaloniaFact]
    public void Presenter_DrawsGlyphsInTheAppsFont_ThenThePlatformsColourEmojiFont()
    {
        // Without the emoji font named, Windows could draw them from Segoe UI Symbol, in black and white (issue #514).
        ThemeTestHost.FluentApp();
        var text = new TextBlock();
        new Window { Content = text }.Show();
        var (_, presenter) = Show("action.connection.new");

        var glyph = presenter.Child.Should().BeOfType<TextBlock>().Subject;
        glyph.FontFamily.Should().BeSameAs(IconPresenter.GlyphFontFamily);
        glyph.FontFamily.FamilyNames.Should().Equal("Inter", IconPresenter.EmojiFontName, "$Default");
        text.FontFamily.FamilyNames[0].Should().Be(glyph.FontFamily.FamilyNames[0],
            "a glyph's first font is the app's own, so its line height, and where the icon sits, are as before");
    }

    [AvaloniaFact]
    public void Presenter_ShowsTheFallbackGlyph_ForAnIdNoSetHas()
    {
        var (_, presenter) = Show("action.nobody.knows");
        GlyphOf(presenter).Should().Be("F");

        presenter.FallbackText = null;
        GlyphOf(presenter).Should().Be("?");

        presenter.IconId = "action.connection.new";
        GlyphOf(presenter).Should().Be("➕");
    }

    [AvaloniaFact]
    public void Presenter_RedrawsWhenTheSetChanges_UntilItLeavesTheScreen()
    {
        var (window, presenter) = Show("tree.folder");

        IconLibrary.Use(MakeSet(("tree.folder", "mine")));
        GlyphOf(presenter).Should().Be("mine");

        window.Content = null;
        UseLucide();
        GlyphOf(presenter).Should().Be("mine", "a detached presenter no longer follows the library");

        window.Content = presenter;
        Dispatcher.UIThread.RunJobs();
        presenter.Child.Should().BeOfType<Viewbox>("attaching again catches up");
    }

    [AvaloniaFact]
    public void Presenter_ColoursPathsFromTheForeground_AndFollowsIt()
    {
        UseLucide();
        var (window, presenter) = Show("tree.folder");
        Shape Path() => presenter.GetVisualDescendants().OfType<Shape>().First();

        var inherited = new SolidColorBrush(0xFF112233);
        window.Foreground = inherited;
        Path().Stroke.Should().BeSameAs(inherited);
        Path().Fill.Should().BeNull();

        var own = new SolidColorBrush(0xFF445566);
        presenter.Foreground = own;
        Path().Stroke.Should().BeSameAs(own);
    }

    [AvaloniaFact]
    public void Presenter_FillsPaths_ForAFillIcon()
    {
        var fill = new IconStyle(IconDrawMode.Fill, 2, PenLineCap.Round, PenLineJoin.Round);
        IconLibrary.Use(new IconSet("mine", "Mine", new Dictionary<string, IconDefinition>
        {
            ["tree.folder"] = new([StreamGeometry.Parse("M0 0h4v4z")], null, fill, 24),
        }));
        var (window, presenter) = Show("tree.folder");
        window.Foreground = Brushes.Teal;

        var path = presenter.GetVisualDescendants().OfType<Shape>().Single();
        path.Fill.Should().BeSameAs(Brushes.Teal);
        path.Stroke.Should().BeNull();
    }

    [AvaloniaTheory]
    [InlineData(16)]
    [InlineData(22)]
    [InlineData(30)]
    public void Presenter_HasTheSameBox_ForGlyphAndDrawnIcons(double size)
    {
        var drawn = IconLibrary.BuiltIn["lucide"].Icons["action.broadcast.toggle"];
        IconLibrary.Use(new IconSet("partial", "Partial", new Dictionary<string, IconDefinition>
        {
            ["action.broadcast.toggle"] = drawn,
        }));
        var glyphPresenter = new IconPresenter { IconId = "action.multiview.toggle", Size = size };
        var drawnPresenter = new IconPresenter { IconId = "action.broadcast.toggle", Size = size };
        var row = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Children = { glyphPresenter, drawnPresenter },
        };
        var window = new Window { Width = 300, Height = 100, Content = row };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        glyphPresenter.Child.Should().BeOfType<TextBlock>();
        drawnPresenter.Child.Should().BeOfType<Viewbox>();
        glyphPresenter.DesiredSize.Should().Be(new Avalonia.Size(size, size));
        drawnPresenter.DesiredSize.Should().Be(new Avalonia.Size(size, size));
        glyphPresenter.Bounds.Size.Should().Be(new Avalonia.Size(size, size));
        drawnPresenter.Bounds.Size.Should().Be(new Avalonia.Size(size, size));
        var glyph = (TextBlock)glyphPresenter.Child!;
        glyph.Bounds.Width.Should().BeGreaterThanOrEqualTo(glyph.DesiredSize.Width, "the glyph isn't clipped by layout");
        glyph.Bounds.Height.Should().BeGreaterThanOrEqualTo(glyph.DesiredSize.Height, "the glyph isn't clipped by layout");
    }

    [AvaloniaFact]
    public void LoadingOrSwitchingSets_OffTheUiThread_IsRefused()
    {
        var lucide = IconLibrary.BuiltIn["lucide"];
        Exception? loadError = null;
        Exception? useError = null;

        // A new thread inherits Avalonia's ExecutionContext (as Fuzzer.Run does), so without the UI-thread check
        // LoadBuiltIn would parse StreamGeometries owned by the worker thread and break later draws (issue #806).
        var worker = new Thread(() =>
        {
            try { IconLibrary.LoadBuiltIn(); }
            catch (Exception ex) { loadError = ex; }

            try { IconLibrary.Use(lucide); }
            catch (Exception ex) { useError = ex; }
        }) { IsBackground = true };
        worker.Start();
        worker.Join();

        loadError.Should().BeOfType<InvalidOperationException>();
        useError.Should().BeOfType<InvalidOperationException>();
    }
}
