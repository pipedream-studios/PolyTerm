using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>A theme's icons and font in the Browse and Installed lists (issue #629).</summary>
public sealed class ThemePreviewTests : IDisposable
{
    private const string Outline = """{ "formatVersion": 1, "id": "own", "style": { "mode": "stroke" }, "icons": { "tree.folder": { "paths": ["M1 1h2"] } } }""";
    private const string Filled = """{ "formatVersion": 1, "id": "own", "style": { "mode": "fill" }, "icons": { "tree.folder": { "paths": ["M1 1h2"] }, "protocol.ssh": { "paths": ["M1 1h2"] }, "protocol.rdp": { "paths": ["M1 1h2"] }, "action.toolbar.customise": { "paths": ["M1 1h2"] } } }""";
    private const string Images = """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "image": "icons/folder.png" }, "protocol.ssh": { "image": "icons/ssh.svg" } } }""";
    private const string Svg = """<svg xmlns="http://www.w3.org/2000/svg" width="24" height="24" viewBox="0 0 24 24"><path d="M2 2h20v20H2z" fill="currentColor"/></svg>""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-preview-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;

    public ThemePreviewTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(_root, baseColors, _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
    }

    public void Dispose()
    {
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static byte[] Png()
    {
        var bytes = new byte[41];
        byte[] start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
        start.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 16);
        return bytes;
    }

    private static byte[] Repository(params (string Path, byte[] Bytes)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry("PolyTerm-Themes-main/");
            foreach (var (path, bytes) in files)
            {
                using var entry = archive.CreateEntry("PolyTerm-Themes-main/" + path).Open();
                entry.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A theme file, with <paramref name="extra"/> (such as a <c>fonts</c> entry) added after its icons.</summary>
    private static string Theme(string id, string icons = "classic", string? extra = null, string? dark = "", string? light = null)
        => ThemeTestHost.Theme(dark, light, id, icons).Replace(
            "\"variants\"", (extra is null ? "" : extra + ", ") + "\"variants\"");

    private ThemePackage Package(string themeJson, params (string Name, byte[] Bytes)[] files) =>
        _installed.ReadRepository(Repository([("themes/a/theme.json", Text(themeJson)), .. files.Select(f => ("themes/a/" + f.Name, f.Bytes))])).Single();

    private ManageThemesWindow OpenBrowse(byte[] zip, Func<string, bool>? isInstalled = null)
    {
        var repo = FakeThemeRepository.FromRepositoryZip(zip);
        var window = new ManageThemesWindow(_manager, _installed, id => _manager.Apply(id, _manager.Appearance))
        {
            GetIndex = repo.GetIndex,
            GetZip = repo.GetZip,
            IsFontInstalled = isInstalled ?? (_ => true),
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.FindControl<TabControl>("Tabs")!.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static ThemeSample Sample(BrowseRow row, int variant = 0) => row.Previews[variant].Sample;

    private BrowseRow RowOf(ThemePackage package, Func<string, bool>? isInstalled = null) =>
        new(package.EntryOf(), package.Theme!, _installed.BaseColors, isInstalled ?? (_ => true));

    [AvaloniaFact]
    public void TheDefaultSet_IsDescribedAsEmoji_AndATheme_WithNoFont_SaysItsFontIsNotSet()
    {
        var sample = Sample(RowOf(Package(Theme("a"))));

        sample.Description.Should().Be("Icons: emoji or text symbols. Font: not set, so the default");
        sample.SampleText.Should().BeNull();
        sample.FontNote.Should().BeNull();
    }

    [AvaloniaTheory]
    [InlineData("lucide", "outline")]
    [InlineData("classic", "emoji or text symbols")]
    public void ABuiltInSet_IsNamedByHowItDraws(string set, string style)
    {
        var sample = Sample(RowOf(Package(Theme("a", set))));

        sample.Description.Should().StartWith($"Icons: {style}.");
        sample.Set.Should().BeSameAs(IconLibrary.BuiltIn[set]);
    }

    [AvaloniaFact]
    public void ASetOfItsOwn_IsNamedByItsStyle_AndOneMissingIcons_UsesTheDefaultsForThose()
    {
        var filled = Sample(RowOf(Package(Theme("a", "./icons.json"), ("icons.json", Text(Filled)))));
        var partial = Sample(RowOf(Package(Theme("a", "./icons.json"), ("icons.json", Text(Outline)))));

        filled.Description.Should().StartWith("Icons: filled.");
        partial.Description.Should().StartWith("Icons: mixed.", "one icon is the set's and three are the default set's");
    }

    [AvaloniaFact]
    public void ImageIcons_AreNamedImages_AndNothingIsReadOrDecodedUntilTheyAreDrawn()
    {
        var package = Package(Theme("a", "./icons.json"), ("icons.json", Text(Images)),
            ("icons/folder.png", Png()), ("icons/ssh.svg", Text(Svg)));
        var row = RowOf(package);

        Sample(row).Description.Should().StartWith("Icons: mixed.", "two icons are images, and two are the default set's");
        var folder = package.Theme!.Icons!.Icons["tree.folder"].Image!.Dark;
        var ssh = package.Theme.Icons.Icons["protocol.ssh"].Image!.Dark;
        ssh.Svg.Should().BeNull("an SVG is only read when the row is drawn");
        folder.Bitmap.Should().NotBeNull("the header was checked at load, and decoding is lazy");
    }

    [AvaloniaFact]
    public void TheSample_DrawsTheFourIcons_AnSvgIsReadOnlyThen_AndOnTheVariantsColours()
    {
        var package = Package(Theme("a", "./icons.json", dark: """ "colors": { "Fluent.WindowBackground": "#102030" } """, light: ""),
            ("icons.json", Text(Images)), ("icons/folder.png", Png()), ("icons/ssh.svg", Text(Svg)));
        var row = RowOf(package);
        var ssh = package.Theme!.Icons!.Icons["protocol.ssh"].Image!.Dark;
        ssh.Svg.Should().BeNull();

        var view = new ThemeSampleView { DataContext = Sample(row, 0) };

        ssh.Svg.Should().NotBeNull("only the four icons shown are read");
        ((ISolidColorBrush)view.Background!).Color.Should().Be(Color.Parse("#102030"));
        var icons = ((StackPanel)((StackPanel)view.Child!).Children[0]).Children.Cast<Panel>().ToList();
        icons.Should().HaveCount(4);
        icons[0].Children.Single().Should().BeOfType<Image>("a PNG");
        icons[1].Children.Single().Should().BeOfType<SvgIconControl>("an SVG");
        icons[2].Children.Single().Should().BeOfType<TextBlock>("the default set's glyph for an icon the set lacks");
    }

    [AvaloniaFact]
    public void AnOutlineSet_IsDrawnAsStrokedPaths_InTheVariantsTextColour_AndAnIconsOwnColourWins()
    {
        var json = Theme("a", "lucide", dark: """ "colors": { "Fluent.WindowBackground": "#101010" }, "iconColors": { "protocol.ssh": "#FF8000" } """, light: "");
        var package = Package(json);
        var row = RowOf(package);

        var dark = new ThemeSampleView { DataContext = Sample(row, 0) };
        var light = new ThemeSampleView { DataContext = Sample(row, 1) };

        Brush(dark, 0).Color.Should().Be(Color.Parse("#FFFFFF"), "white text on Dark");
        Brush(dark, 1).Color.Should().Be(Color.Parse("#FF8000"));
        Brush(light, 0).Color.Should().Be(Color.Parse("#000000"), "black text on Light");

        static ISolidColorBrush Brush(ThemeSampleView view, int index)
        {
            var frame = (Panel)((StackPanel)((StackPanel)view.Child!).Children[0]).Children[index];
            var canvas = (Canvas)((Viewbox)frame.Children.Single()).Child!;
            return (ISolidColorBrush)canvas.Children.OfType<Avalonia.Controls.Shapes.Path>().First().Stroke!;
        }
    }

    [AvaloniaFact]
    public void AThemesFont_IsShownInThatFontAndSize_OnTheVariantsColours()
    {
        var package = Package(Theme("a", extra: """ "fonts": { "ui": { "family": "Fira Sans", "size": 13 } } """));
        var sample = Sample(RowOf(package, name => name == "Fira Sans"));

        sample.Description.Should().EndWith("Font: Fira Sans 13");
        sample.SampleText.Should().Be("a");
        sample.SampleSize.Should().Be(13);
        sample.SampleFamily.Name.Should().StartWith("Fira Sans");

        var view = new ThemeSampleView { DataContext = sample };
        var line = ((StackPanel)view.Child!).Children.OfType<TextBlock>().Single();
        line.Text.Should().Be("a");
        line.FontSize.Should().Be(13);
        line.FontFamily.Name.Should().StartWith("Fira Sans");
    }

    [AvaloniaFact]
    public void AFontThatIsntInstalled_IsSaidSo_AndNotShownInAnotherFont()
    {
        var package = Package(Theme("a", extra: """ "fonts": { "ui": { "family": "Nonexistent Sans", "size": 13 } } """));
        var sample = Sample(RowOf(package, _ => false));

        sample.SampleText.Should().BeNull();
        sample.FontNote.Should().Be("Nonexistent Sans isn't installed here");
        sample.Description.Should().EndWith("Font: Nonexistent Sans, which isn't installed on this computer");

        var view = new ThemeSampleView { DataContext = sample };
        ((StackPanel)view.Child!).Children.OfType<TextBlock>().Single().Text.Should().Be("Nonexistent Sans isn't installed here");
    }

    [AvaloniaFact]
    public void AnInterOnlyOrSizeOnlyFont_NeedsNoInstalledFont_AndIsShownInInter()
    {
        var inter = Sample(RowOf(Package(Theme("a", extra: """ "fonts": { "ui": { "family": "Inter", "size": 12 } } """)), _ => false));
        var sized = Sample(RowOf(Package(Theme("a", extra: """ "fonts": { "ui": { "size": 15 } } """)), _ => false));

        inter.Description.Should().EndWith("Font: Inter 12");
        sized.Description.Should().EndWith("Font: Inter 15");
        sized.SampleSize.Should().Be(15);
    }

    [AvaloniaFact]
    public void TheBrowseList_ShowsASamplePerVariant_WithTheDescriptionForScreenReaders()
    {
        var json = Theme("a", "lucide", extra: """ "fonts": { "ui": { "size": 13 } } """, dark: "", light: "");
        var window = OpenBrowse(Repository(("themes/a/theme.json", Text(json))));

        var views = window.FindControl<ListBox>("BrowseList")!.GetVisualDescendants().OfType<ThemeSampleView>().ToList();

        views.Should().HaveCount(2, "Dark and Light");
        views.Should().OnlyContain(v => Avalonia.Automation.AutomationProperties.GetName(v) == "Icons: outline. Font: Inter 13");
        window.Close();
    }

    [AvaloniaFact]
    public void TheInstalledList_HasTheSameSample()
    {
        var window = OpenBrowse(Repository(("themes/a/theme.json", Text(Theme("a")))));
        var rows = window.FindControl<ListBox>("ThemeList")!.Items.Cast<ThemeRow>().ToList();

        rows.Should().OnlyContain(row => row.Previews.Count > 0);
        rows.Single(row => row.Id == BuiltInThemes.DefaultId).Previews[0].Sample.Description.Should().StartWith("Icons: emoji or text symbols.");
        window.Close();
    }

    [AvaloniaFact]
    public async Task ClosingTheWindow_ReleasesTheBrowsePictures_AndLeavesABuiltInSetAlone()
    {
        var window = OpenBrowse(Repository(
            ("themes/a/theme.json", Text(Theme("a", "./icons.json"))), ("themes/a/icons.json", Text(Images)),
            ("themes/a/icons/folder.png", Png()), ("themes/a/icons/ssh.svg", Text(Svg)),
            ("themes/b/theme.json", Text(Theme("b", "lucide")))));
        var row = window.FindControl<ListBox>("BrowseList")!.Items.Cast<BrowseRow>().First(r => r.Id == "a");
        await window.LoadIconsAsync(row);
        var file = row.Theme.Icons!.Icons["tree.folder"].Image!.Dark;
        file.Bitmap.Should().NotBeNull();

        var close = () => window.Close();

        close.Should().NotThrow();
        IconLibrary.BuiltIn["lucide"].Icons["tree.folder"].Paths.Should().NotBeEmpty();
    }
}
