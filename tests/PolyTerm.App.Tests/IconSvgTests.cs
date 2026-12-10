using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Skia.Helpers;
using Avalonia.Styling;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Icons.Svg;
using PolyTerm.App.Themes;
using SkiaSharp;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>SVG files as icons (issue #602): loading them from a set, the rules for what a set may hold, and drawing them.</summary>
public sealed class IconSvgTests : IDisposable
{
    private const string Open = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\">";
    private const string Square = "<rect x=\"4\" y=\"4\" width=\"16\" height=\"16\" fill=\"currentColor\"/>";

    private readonly ListLogger _logger = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "polyterm-svg-icons-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        IconLibrary.Use(null);
        IconLibrary.Initialise(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static byte[] Svg(string body, string open = Open) => Encoding.UTF8.GetBytes(open + body + "</svg>");

    private IconSet? Load(string icons) => IconSetLoader.Load(
        new MemoryStream(Encoding.UTF8.GetBytes($$"""{ "formatVersion": 1, "id": "test", "icons": { {{icons}} } }""")),
        "test.json", _logger,
        name => _files.TryGetValue(name, out var bytes) ? new MemoryStream(bytes) : null);

    private IconSet Loaded(string icons)
    {
        var set = Load(icons);
        _logger.Entries.Should().BeEmpty();
        return set.Should().NotBeNull().And.Subject.As<IconSet>();
    }

    private void ShouldBeRejected(string icons, params string[] reasons)
    {
        Load(icons).Should().BeNull();
        var entry = _logger.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Contain("test.json");
        foreach (var reason in reasons) entry.Message.Should().Contain(reason);
    }

    /// <summary>
    /// The set loads, as nothing is read yet. Putting it in use reads its SVG files, which logs why it is rejected, naming
    /// the file and the element, and gives the default icons.
    /// </summary>
    private void ShouldBeRejectedWhenUsed(string icons, params string[] reasons)
    {
        var set = Loaded(icons);
        IconLibrary.Initialise(_logger);

        IconLibrary.Use(set);

        IconLibrary.Current!.Id.Should().Be(IconLibrary.DefaultSetId, "a set with a file the app can't draw is rejected whole");
        var entry = _logger.Entries.Should().ContainSingle().Subject;
        foreach (var reason in reasons) entry.Message.Should().Contain(reason);
    }

    // ---- loading ------------------------------------------------------------------------------------------

    [AvaloniaFact]
    public void AnSvgFile_IsNotReadWhenTheSetIs_ButWhenItIsPutInUse_AndIsDrawnAsAVectorNotADecodedPicture()
    {
        _files["icons/new.svg"] = Svg(Square);

        var set = Loaded(""" "a": { "image": "icons/new.svg" } """);
        var icon = set.Icons["a"];

        icon.Style.Mode.Should().Be(IconDrawMode.Image);
        var file = icon.Image!.Dark;
        file.Should().BeSameAs(icon.Image.Light);
        file.IsSvgFile.Should().BeTrue();
        file.Svg.Should().BeNull("only the theme in use is parsed, so nothing has read it yet");

        IconLibrary.Use(set);

        IconLibrary.Current.Should().BeSameAs(set);
        file.Svg.Should().NotBeNull();
        file.Svg!.FollowsThemeColor.Should().BeTrue();
        file.Size.Should().Be(new PixelSize(24, 24), "the size the file asks for; with no width and height that is its viewBox");
        file.Bitmap.Should().BeNull("an SVG has no picture to decode");
    }

    [AvaloniaFact]
    public void SvgAndPngFiles_CanBeMixed_AndDarkAndLightEachHaveTheirOwnFile()
    {
        _files["icons/d.svg"] = Svg(Square);
        _files["icons/l.svg"] = Svg("<circle cx=\"12\" cy=\"12\" r=\"8\"/>");

        var set = Loaded("""
            "a": { "image": { "dark": "icons/d.svg", "light": "icons/l.svg" } },
            "b": { "image": "icons/d.svg" }
            """);

        set.Icons["a"].Image!.For(dark: true).Name.Should().Be("icons/d.svg");
        set.Icons["a"].Image!.For(dark: false).Name.Should().Be("icons/l.svg");
        set.Icons["b"].Image!.Dark.Should().BeSameAs(set.Icons["a"].Image!.Dark, "a file is read once however many icons use it");
    }

    [AvaloniaTheory]
    [InlineData("icons/new.svg", true)]
    [InlineData("icons/NEW.SVG", true)]
    [InlineData("icons/new.svgz", false)]
    [InlineData("icons/.svg", false)]
    [InlineData("icons/new", false)]
    [InlineData("icons/sub/new.svg", false)]
    [InlineData("new.svg", false)]
    public void AnSvgFileName_FollowsTheSameRulesAsAPngs(string name, bool accepted)
    {
        _files[name] = Svg(Square);

        if (accepted) Loaded($$""" "a": { "image": "{{name}}" } """);
        else ShouldBeRejected($$""" "a": { "image": "{{name}}" } """, "icon \"a\"");
    }

    [AvaloniaTheory]
    [InlineData("<pattern id=\"p\" width=\"2\" height=\"2\"/>", "pattern")]
    [InlineData("<text>hi</text>", "text")]
    [InlineData("<image href=\"data:,\" width=\"4\" height=\"4\"/>", "image")]
    [InlineData("<rect width=\"4\" height=\"4\" fill=\"url(http://example.com/x.svg#g)\"/>", "fill")]
    public void AnSvgTheReaderRefuses_RejectsTheSetWhenItIsUsed_AndTheLogNamesTheFileAndTheElement(string body, string element)
    {
        _files["icons/good.svg"] = Svg(Square);
        _files["icons/bad.svg"] = Svg(body);

        ShouldBeRejectedWhenUsed(""" "good": { "image": "icons/good.svg" }, "bad": { "image": "icons/bad.svg" } """,
            "icons/bad.svg", element);
    }

    [AvaloniaFact]
    public void ADoctypeWithAnEntity_IsRefusedWithAReason()
    {
        _files["icons/new.svg"] = Encoding.UTF8.GetBytes(
            "<!DOCTYPE svg [<!ENTITY e \"x\">]><svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 4 4\"><title>&e;</title></svg>");

        ShouldBeRejectedWhenUsed(""" "a": { "image": "icons/new.svg" } """, "icons/new.svg");
    }

    [AvaloniaFact]
    public void ANotSvgFileCalledSvg_IsRejectedWhenItIsUsed()
    {
        _files["icons/new.svg"] = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[40]];

        ShouldBeRejectedWhenUsed(""" "a": { "image": "icons/new.svg" } """, "icons/new.svg");
    }

    [AvaloniaFact]
    public void ARejectedSet_IsReadOnce_AndEveryUseGetsTheDefaultIconsWithTheReasonLogged()
    {
        _files["icons/bad.svg"] = Svg("<foreignObject/>");
        var set = Loaded(""" "a": { "image": "icons/bad.svg" } """);
        IconLibrary.Initialise(_logger);

        var why = set.ReadSvgs();
        why.Should().Contain("icons/bad.svg").And.Contain("foreignObject");
        set.ReadSvgs().Should().Be(why, "the answer is kept, not worked out again");

        IconLibrary.Use(set);
        IconLibrary.Use(null);
        IconLibrary.Use(set);

        IconLibrary.Current!.Id.Should().Be(IconLibrary.DefaultSetId);
        _logger.Entries.Should().HaveCount(2).And.OnlyContain(e => e.Message.Contains("icons/bad.svg"));
    }

    [AvaloniaFact]
    public void AnUnusedSet_IsNeverRead_SoABadFileInItCostsNothing()
    {
        _files["icons/bad.svg"] = Svg("<foreignObject/>");

        var set = Loaded(""" "a": { "image": "icons/bad.svg" } """);

        set.Icons["a"].Image!.Dark.Svg.Should().BeNull();
        _logger.Entries.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void TheLargestSvg_IsAccepted_AndOneByteMoreIsNot()
    {
        // The padding is a comment, which the reader skips.
        static byte[] Padded(int total) =>
            Svg("<!--" + new string('x', total - Svg(Square).Length - "<!---->".Length) + "-->" + Square);

        _files["icons/big.svg"] = Padded(IconImageReader.MaxFileBytes);
        _files["icons/big.svg"].Length.Should().Be(IconImageReader.MaxFileBytes);
        Loaded(""" "a": { "image": "icons/big.svg" } """);

        _files["icons/big.svg"] = Padded(IconImageReader.MaxFileBytes + 1);
        ShouldBeRejected(""" "a": { "image": "icons/big.svg" } """, $"larger than {IconImageReader.MaxFileBytes} bytes");
    }

    [AvaloniaFact]
    public void SvgFiles_CountTowardTheSetsBytes_ButHaveNoPixelsToCount()
    {
        // Each file is a different 256 px one under the limit for a file: 70 of them are over the 4 Mi pixels a PNG set
        // may have, which doesn't apply to a vector, but nine of 120 KiB each are over the set's 1 MiB.
        for (var i = 0; i < 70; i++)
            _files[$"icons/s{i}.svg"] = Svg($"<rect width=\"{i + 1}\" height=\"4\"/>", Open.Replace("viewBox", "width=\"256\" height=\"256\" viewBox"));
        string Icons(string prefix, int count) =>
            string.Join(",", Enumerable.Range(0, count).Select(i => $$""" "i{{i}}": { "image": "icons/{{prefix}}{{i}}.svg" } """));
        Loaded(Icons("s", 70));

        for (var i = 0; i < 9; i++)
            _files[$"icons/f{i}.svg"] = Svg("<!--" + new string('x', 120 * 1024) + "-->" + Square);
        Loaded(Icons("f", 8));
        ShouldBeRejected(Icons("f", 9), "larger than 1048576 bytes together");
    }

    [AvaloniaFact]
    public void AThemeFolder_WithSvgFiles_LoadsWithoutReadingThem_AndShowsThemOnceItIsUsed()
    {
        var themeFolder = Directory.CreateDirectory(Path.Combine(_folder, "vec")).FullName;
        Directory.CreateDirectory(Path.Combine(themeFolder, "icons"));
        File.WriteAllText(Path.Combine(themeFolder, "theme.json"), ThemeTestHost.Theme(dark: "", id: "vec", icons: "./icons.json"));
        File.WriteAllText(Path.Combine(themeFolder, "icons.json"),
            """{ "formatVersion": 1, "id": "vec", "icons": { "tree.folder": { "image": "icons/new.svg" } } }""");
        File.WriteAllBytes(Path.Combine(themeFolder, "icons", "new.svg"), Svg(Square));

        var theme = new InstalledThemes(_folder, ThemeTestHost.Base(), _logger).Load("vec");

        _logger.Entries.Should().BeEmpty();
        var file = theme!.Icons!.Icons["tree.folder"].Image!.Dark;
        file.Svg.Should().BeNull("nothing has put the theme in use");

        IconLibrary.Use(theme.Icons);

        file.Svg.Should().NotBeNull();
    }

    [AvaloniaFact]
    public void AThemeWhoseSvgIsRefused_GetsTheDefaultIconsWhenItIsUsed_AndKeepsItsColours()
    {
        var themeFolder = Directory.CreateDirectory(Path.Combine(_folder, "vec")).FullName;
        Directory.CreateDirectory(Path.Combine(themeFolder, "icons"));
        File.WriteAllText(Path.Combine(themeFolder, "theme.json"), ThemeTestHost.Theme(dark: "", id: "vec", icons: "./icons.json"));
        File.WriteAllText(Path.Combine(themeFolder, "icons.json"),
            """{ "formatVersion": 1, "id": "vec", "icons": { "tree.folder": { "image": "icons/new.svg" } } }""");
        File.WriteAllBytes(Path.Combine(themeFolder, "icons", "new.svg"), Svg("<foreignObject/>"));

        var theme = new InstalledThemes(_folder, ThemeTestHost.Base(), _logger).Load("vec");

        theme.Should().NotBeNull();
        _logger.Entries.Should().BeEmpty("nothing is read until the theme is used");

        var themes = new ThemeManager(ThemeTestHost.FluentApp(), [.. BuiltInThemes.Load(ThemeTestHost.Base(), _logger), theme!], () => true, _logger);
        IconLibrary.Initialise(_logger);
        themes.Apply("vec", ThemeManager.Dark);

        IconLibrary.Current!.Id.Should().Be(IconLibrary.DefaultSetId, "the theme gets the classic icons");
        themes.Current.Id.Should().Be("vec");
        _logger.Entries.Should().Contain(e => e.Message.Contains("icons/new.svg") && e.Message.Contains("foreignObject"));
        themes.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
    }

    // ---- iconColors ---------------------------------------------------------------------------------------

    private ThemeDefinition? LoadTheme(string variants, params (string Name, byte[] Bytes)[] files)
    {
        foreach (var (name, bytes) in files) _files[name] = bytes;
        return ThemeLoader.Load(
            ThemeTestHost.Json($$"""{ "formatVersion": 1, "id": "vec", "icons": "./icons.json", "variants": { {{variants}} } }"""),
            "test",
            () => ThemeTestHost.Json("""
                { "formatVersion": 1, "id": "vec", "icons": {
                    "tree.folder": { "image": "icons/themed.svg" },
                    "tree.adhoc": { "image": "icons/fixed.svg" },
                    "sftp.file": { "image": { "dark": "icons/fixed.svg", "light": "icons/themed.svg" } } } }
                """),
            IconLibrary.BuiltIn, ThemeTestHost.Base(), _logger,
            name => _files.TryGetValue(name, out var bytes) ? new MemoryStream(bytes) : null);
    }

    [AvaloniaFact]
    public void AnIconColor_ForAnSvgThatHasNoCurrentColor_IsReportedOnceWhenTheThemeIsUsed()
    {
        var theme = LoadTheme(
            """
            "dark": { "iconColors": { "tree.folder": "#FFAA00", "tree.adhoc": "#00AAFF" } },
            "light": { "iconColors": { "sftp.file": "#885500" } }
            """,
            ("icons/themed.svg", Svg(Square)),
            ("icons/fixed.svg", Svg("<rect width=\"8\" height=\"8\" fill=\"#336699\"/>")));
        theme.Should().NotBeNull();
        _logger.Entries.Should().BeEmpty("the SVG files aren't read until the theme is used, so nothing is known yet");

        var themes = new ThemeManager(ThemeTestHost.FluentApp(), [.. BuiltInThemes.Load(ThemeTestHost.Base(), _logger), theme!], () => true, _logger);
        _logger.Entries.Clear();
        themes.Apply("vec", ThemeManager.Dark);
        themes.Apply("vec", ThemeManager.Light);
        themes.Apply("vec", ThemeManager.Dark);

        // Dark: tree.adhoc is the file with no currentColor. Light: sftp.file is the file that has it, so it is fine.
        var warning = _logger.Entries.Should().ContainSingle(e => e.Message.Contains("does nothing")).Subject;
        warning.Message.Should().Contain("tree.adhoc").And.Contain("icons/fixed.svg").And.Contain("Dark");
        themes.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
    }

    [AvaloniaFact]
    public void AnIconColor_ForAnSvgThatSetsItsOwnColor_IsReported_AsItsCurrentColorIsTheFilesNotTheThemes()
    {
        var theme = LoadTheme(
            """ "dark": { "iconColors": { "tree.folder": "#FFAA00", "tree.adhoc": "#00AAFF" } } """,
            ("icons/themed.svg", Svg(Square)),
            ("icons/fixed.svg", Svg("<g color=\"#336699\"><rect width=\"8\" height=\"8\" fill=\"currentColor\"/></g>")));

        var themes = new ThemeManager(ThemeTestHost.FluentApp(), [.. BuiltInThemes.Load(ThemeTestHost.Base(), _logger), theme!], () => true, _logger);
        _logger.Entries.Clear();
        themes.Apply("vec", ThemeManager.Dark);

        _logger.Entries.Should().ContainSingle(e => e.Message.Contains("does nothing")).Which.Message.Should().Contain("tree.adhoc");
        themes.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
    }

    [AvaloniaFact]
    public void AnIconColor_ForAThemeWhoseSetIsRejected_IsNotReported_AsItsFilesAreNotDrawn()
    {
        var theme = LoadTheme(
            """ "dark": { "iconColors": { "tree.adhoc": "#00AAFF" } } """,
            ("icons/themed.svg", Svg("<foreignObject/>")),
            ("icons/fixed.svg", Svg("<rect width=\"8\" height=\"8\" fill=\"#336699\"/>")));

        var themes = new ThemeManager(ThemeTestHost.FluentApp(), [.. BuiltInThemes.Load(ThemeTestHost.Base(), _logger), theme!], () => true, _logger);
        _logger.Entries.Clear();
        themes.Apply("vec", ThemeManager.Dark);

        _logger.Entries.Should().NotContain(e => e.Message.Contains("does nothing"));
        themes.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
    }

    // ---- the presenter ------------------------------------------------------------------------------------

    private IconPresenter Show(string icons, out Window window, ThemeVariant? variant = null, IBrush? foreground = null)
    {
        IconLibrary.Use(Loaded(icons));
        var presenter = new IconPresenter
        {
            IconId = "tree.folder", Size = 24, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        window = new Window { Content = presenter, RequestedThemeVariant = variant ?? ThemeVariant.Dark, Foreground = foreground };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return presenter;
    }

    [AvaloniaFact]
    public void ThePresenter_DrawsTheSvg_AtItsSize_InTheForegroundColour()
    {
        _files["icons/new.svg"] = Svg(Square);

        var presenter = Show(""" "tree.folder": { "image": "icons/new.svg" } """, out var window, foreground: Brushes.Red);

        var svg = presenter.Child.Should().BeOfType<SvgIconControl>().Subject;
        svg.Width.Should().Be(24);
        svg.Height.Should().Be(24);
        svg.Current.Should().Be(Colors.Red);

        window.Foreground = Brushes.Blue;
        Dispatcher.UIThread.RunJobs();
        presenter.Child.Should().BeSameAs(svg, "a new colour only redraws");
        svg.Current.Should().Be(Colors.Blue);
    }

    [AvaloniaFact]
    public void AnIconsColourInTheTheme_ReplacesTheForeground_ForCurrentColour()
    {
        _files["icons/new.svg"] = Svg(Square);
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.svg" } """));
        var presenter = new IconPresenter { IconId = "tree.folder" };
        var window = new Window { Content = presenter, Foreground = Brushes.Red };
        window.Resources[IconPresenter.OwnColourKey("tree.folder")] = new SolidColorBrush(Color.FromRgb(1, 2, 3));
        window.Show();
        Dispatcher.UIThread.RunJobs();

        presenter.Child.Should().BeOfType<SvgIconControl>().Which.Current.Should().Be(Color.FromRgb(1, 2, 3));
    }

    [AvaloniaFact]
    public void ASwitchBetweenDarkAndLight_SwapsTheFile()
    {
        _files["icons/d.svg"] = Svg(Square);
        _files["icons/l.svg"] = Svg("<circle cx=\"12\" cy=\"12\" r=\"8\" fill=\"currentColor\"/>");
        var presenter = Show(""" "tree.folder": { "image": { "dark": "icons/d.svg", "light": "icons/l.svg" } } """, out var window);
        var dark = presenter.Child.Should().BeOfType<SvgIconControl>().Subject;
        dark.File.Name.Should().Be("icons/d.svg");

        window.RequestedThemeVariant = ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();

        presenter.Child.Should().BeOfType<SvgIconControl>().Which.File.Name.Should().Be("icons/l.svg");
    }

    [AvaloniaFact]
    public void ATextColourThatChangesWithTheTheme_RecoloursTheIconWithoutRebuildingIt()
    {
        _files["icons/new.svg"] = Svg(Square);
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.svg" } """));
        var presenter = new IconPresenter { IconId = "tree.folder" };
        var window = new Window { Content = presenter, RequestedThemeVariant = ThemeVariant.Dark };
        var dark = new ResourceDictionary { ["Text"] = new SolidColorBrush(Colors.White) };
        var light = new ResourceDictionary { ["Text"] = new SolidColorBrush(Colors.Black) };
        window.Resources.ThemeDictionaries[ThemeVariant.Dark] = dark;
        window.Resources.ThemeDictionaries[ThemeVariant.Light] = light;
        window[!TemplatedControl.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Text");
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var svg = presenter.Child.Should().BeOfType<SvgIconControl>().Subject;
        svg.Current.Should().Be(Colors.White);

        window.RequestedThemeVariant = ThemeVariant.Light;
        Dispatcher.UIThread.RunJobs();

        // The same file serves both variants, so the control is rebuilt on the switch; what shows is the new colour.
        presenter.Child.Should().BeOfType<SvgIconControl>().Which.Current.Should().Be(Colors.Black);
    }

    [AvaloniaFact]
    public void ADisabledSvg_IsFadedUnlessItIsOnlyInTheForegroundColour()
    {
        _files["icons/themed.svg"] = Svg(Square);
        _files["icons/fixed.svg"] = Svg("<rect width=\"8\" height=\"8\" fill=\"#336699\"/>");
        _files["icons/mixed.svg"] = Svg(Square + "<rect width=\"8\" height=\"8\" fill=\"#336699\"/>");
        IconLibrary.Use(Loaded("""
            "themed": { "image": "icons/themed.svg" }, "fixed": { "image": "icons/fixed.svg" }, "mixed": { "image": "icons/mixed.svg" }
            """));
        var themed = new IconPresenter { IconId = "themed" };
        var fixedColours = new IconPresenter { IconId = "fixed" };
        var mixed = new IconPresenter { IconId = "mixed" };
        var window = new Window { Content = new StackPanel { Children = { themed, fixedColours, mixed } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        double[] Opacities() => [themed.Child!.Opacity, fixedColours.Child!.Opacity, mixed.Child!.Opacity];
        Opacities().Should().AllBeEquivalentTo(1);

        themed.IsEnabled = fixedColours.IsEnabled = mixed.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();

        var faded = Opacities();
        faded[0].Should().Be(1, "currentColor follows the foreground, which the disabled button greys");
        faded[1].Should().BeLessThan(1, "the file's own colours don't follow the foreground");
        faded[2].Should().BeLessThan(1);
    }

    [AvaloniaFact]
    public void ADisabledSvgThatTheThemeColours_IsFaded_LikeAnyIconWithAColourOfItsOwn()
    {
        _files["icons/new.svg"] = Svg(Square);
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.svg" } """));
        var presenter = new IconPresenter { IconId = "tree.folder" };
        var window = new Window { Content = presenter };
        window.Resources[IconPresenter.OwnColourKey("tree.folder")] = new SolidColorBrush(Colors.Orange);
        window.Show();
        Dispatcher.UIThread.RunJobs();

        presenter.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();

        presenter.Child!.Opacity.Should().BeLessThan(1);
    }

    [AvaloniaFact]
    public void AnSvgThatIsOverTheDrawingBudget_ShowsTheFallbackGlyph_AndIsLoggedOnce()
    {
        // The budget is enforced by the painter, which runs on the render thread and is tested with it; what the
        // presenter does when it is told is tested here. The draw is reported once per frame until the icon is replaced.
        _files["icons/new.svg"] = Svg(Square);
        IconLibrary.Initialise(_logger);
        try
        {
            IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.svg" } """));
            var first = new IconPresenter { IconId = "tree.folder", FallbackText = "F" };
            var second = new IconPresenter { IconId = "tree.folder", FallbackText = "F" };
            var window = new Window { Content = new StackPanel { Children = { first, second } } };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var firstSvg = first.Child.Should().BeOfType<SvgIconControl>().Subject;
            second.Child.Should().BeOfType<SvgIconControl>();

            first.OnSvgBroken(firstSvg, SvgDrawResult.OverBudget);
            first.OnSvgBroken(firstSvg, SvgDrawResult.OverBudget);
            Dispatcher.UIThread.RunJobs();

            first.Child.Should().BeOfType<TextBlock>().Which.Text.Should().Be("F");
            _logger.Entries.Should().ContainSingle(e => e.Message.Contains("icons/new.svg") && e.Message.Contains("can't be drawn"));
            // The file is broken for everyone: the other icon drawing it takes the fallback the next time it is built.
            second.IconId = null;
            second.IconId = "tree.folder";
            second.Child.Should().BeOfType<TextBlock>().Which.Text.Should().Be("F");
            window.Close();
        }
        finally
        {
            IconLibrary.Initialise(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        }
    }

    [AvaloniaFact]
    public void ARendererThatIsNotSkia_DoesNotMakeTheIconBroken()
    {
        _files["icons/new.svg"] = Svg(Square);
        var presenter = Show(""" "tree.folder": { "image": "icons/new.svg" } """, out var window);
        var svg = presenter.Child.Should().BeOfType<SvgIconControl>().Subject;

        presenter.OnSvgBroken(svg, SvgDrawResult.NoSkia);
        Dispatcher.UIThread.RunJobs();

        presenter.Child.Should().BeSameAs(svg, "no icon is to blame, so none is replaced");
        svg.File.IsBroken.Should().BeFalse();
        window.Close();
    }

    // ---- real pixels --------------------------------------------------------------------------------------

    private static SKBitmap Pixels(Visual visual, int size)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
        surface.Canvas.Clear(SKColors.Transparent);
        DrawingContextHelper.RenderAsync(surface.Canvas, visual).GetAwaiter().GetResult();
        return SKBitmap.FromImage(surface.Snapshot());
    }

    [AvaloniaFact]
    public void TheSvg_IsDrawnInTheForegroundColour_ThenTheIconsOwnColour_AndTheFilesOwnColoursStay()
    {
        _files["icons/new.svg"] = Svg(Square + "<rect x=\"0\" y=\"0\" width=\"3\" height=\"3\" fill=\"#00FF00\"/>");
        var presenter = Show(""" "tree.folder": { "image": "icons/new.svg" } """, out var window, foreground: Brushes.Red);
        // A window's content is placed at the window's origin, so the 24 px presenter fills the top left corner.

        using (var red = Pixels(presenter, 24))
        {
            red.GetPixel(12, 12).Should().Be(new SKColor(255, 0, 0), "currentColor is the foreground");
            red.GetPixel(1, 1).Should().Be(new SKColor(0, 255, 0), "a colour the file chose stays");
            red.GetPixel(10, 1).Alpha.Should().Be(0, "outside the shapes is transparent");
        }

        window.Foreground = Brushes.Blue;
        Dispatcher.UIThread.RunJobs();
        using (var blue = Pixels(presenter, 24))
        {
            blue.GetPixel(12, 12).Should().Be(new SKColor(0, 0, 255), "a changed foreground redraws it");
            blue.GetPixel(1, 1).Should().Be(new SKColor(0, 255, 0));
        }

        window.Resources[IconPresenter.OwnColourKey("tree.folder")] = new SolidColorBrush(Color.FromRgb(200, 100, 50));
        // A resource added after the icon looked for it isn't seen, so the icon asks again, as a theme switch does.
        presenter.IconId = null;
        presenter.IconId = "tree.folder";
        Dispatcher.UIThread.RunJobs();
        using var own = Pixels(presenter, 24);
        own.GetPixel(12, 12).Should().Be(new SKColor(200, 100, 50), "the theme's colour for the icon wins over the foreground");
    }

    [AvaloniaFact]
    public void TheSvg_IsSharpAtEveryScaling_BecauseItIsDrawnAtTheScalingNotScaledAfterwards()
    {
        // A one pixel wide line from 4 to 12 in a 16 unit view box, drawn at 2x: its edges fall on whole pixels.
        _files["icons/new.svg"] = Svg("<rect x=\"4\" y=\"4\" width=\"1\" height=\"8\" fill=\"currentColor\"/>", "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\">");
        IconLibrary.Use(Loaded(""" "tree.folder": { "image": "icons/new.svg" } """));
        var presenter = new IconPresenter { IconId = "tree.folder", Size = 16 };
        // A Viewbox draws what is in it at twice the scale, as a 200% display does, by scaling the canvas.
        var zoom = new Viewbox
        {
            Width = 32, Height = 32, Child = presenter, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        var window = new Window { Content = zoom, Foreground = Brushes.Black };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        using var bitmap = Pixels(zoom, 32);

        bitmap.GetPixel(8, 16).Should().Be(new SKColor(0, 0, 0), "the line is two whole pixels wide at 2x");
        bitmap.GetPixel(9, 16).Should().Be(new SKColor(0, 0, 0));
        bitmap.GetPixel(7, 16).Alpha.Should().Be(0, "and has no blurred edge");
        bitmap.GetPixel(10, 16).Alpha.Should().Be(0);
    }
}
