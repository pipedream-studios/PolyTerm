using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

using static PolyTerm.App.Tests.ThemeTestHost;

namespace PolyTerm.App.Tests;

/// <summary>
/// A theme's UI font (issue #528): the <c>fonts</c> section of a theme file, the font the app then uses, the
/// user's own choice, which wins, and the Interface Font window.
/// </summary>
public sealed class InterfaceFontTests : IDisposable
{
    private readonly ListLogger _log = new();
    private readonly HashSet<string> _installed = new(StringComparer.OrdinalIgnoreCase) { "Fira Sans", "Ubuntu" };

    public void Dispose()
    {
        // The test app is shared: leave Fluent's font as it was.
        Application.Current!.Resources.Remove(InterfaceFont.FamilyKey);
        Application.Current!.Resources.Remove(InterfaceFont.SizeKey);
    }

    private static string WithFonts(string fonts) => $$"""
        { "formatVersion": 1, "id": "mine", "fonts": {{fonts}}, "variants": { "dark": {} } }
        """;

    private InterfaceFont Font() => new(FluentApp(), _installed.Contains, _log);

    private static object? Resource(string key) =>
        Application.Current!.Resources.TryGetValue(key, out var value) ? value : null;

    // --- The theme file ---

    [AvaloniaFact]
    public void Loader_ReadsTheFamilyAndSize()
    {
        var theme = Load(WithFonts("""{ "ui": { "family": " Fira Sans ", "size": 13 } }"""), _log)!;

        theme.Font.Should().Be(new ThemeFont("Fira Sans", 13));
        _log.Entries.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Loader_LeavesTheFontAlone_WithoutAFontsSection()
    {
        Load(Theme(dark: ""), _log)!.Font.Should().BeNull();
        _log.Entries.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("""{ "ui": { "family": "Fira Sans", "size": 10.5 } }""", "Fira Sans", null)]
    [InlineData("""{ "ui": { "family": "Fira Sans", "size": 17 } }""", "Fira Sans", null)]
    [InlineData("""{ "ui": { "family": "Fira Sans", "size": "13" } }""", "Fira Sans", null)]
    [InlineData("""{ "ui": { "family": "Inter, Comic Sans MS", "size": 12 } }""", null, 12.0)]
    [InlineData("""{ "ui": { "family": "avares://PolyTerm/Assets#Evil", "size": 12 } }""", null, 12.0)]
    [InlineData("""{ "ui": { "family": "Fira​Sans", "size": 12 } }""", null, 12.0)]
    [InlineData("""{ "ui": { "family": 4, "size": 12 } }""", null, 12.0)]
    public void Loader_DropsAPartItCantUse_WithALogLine(string fonts, string? family, double? size)
    {
        var theme = Load(WithFonts(fonts), _log)!;

        theme.Should().NotBeNull("a bad font costs the theme only that part");
        theme.Font.Should().Be(new ThemeFont(family, size));
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("fonts.ui.");
    }

    [AvaloniaTheory]
    [InlineData("[]")]
    [InlineData("""{ "ui": "Fira Sans" }""")]
    [InlineData("""{ "ui": { "family": "", "size": 99 } }""")]
    public void Loader_IgnoresAFontsSectionItCantUse(string fonts)
    {
        var theme = Load(WithFonts(fonts), _log)!;

        theme.Should().NotBeNull();
        theme.Font.Should().BeNull();
        _log.Warnings.Should().NotBeEmpty();
    }

    [AvaloniaFact]
    public void Loader_IgnoresUnknownFontEntries_WithAnInformationLine()
    {
        var theme = Load(WithFonts("""{ "terminal": {}, "ui": { "size": 15, "spacing": 2 } }"""), _log)!;

        theme.Font.Should().Be(new ThemeFont(null, 15));
        _log.Warnings.Should().BeEmpty();
        _log.Messages.Should().Contain(m => m.Contains("\"fonts.terminal\"")).And.Contain(m => m.Contains("\"fonts.ui.spacing\""));
    }

    // --- The font in use ---

    [AvaloniaFact]
    public void TheDefault_LeavesFluentsResourcesAlone()
    {
        var font = Font();
        font.Apply(new ThemeFont("Fira Sans", 15), null, null);
        font.Apply(null, null, null);

        Resource(InterfaceFont.FamilyKey).Should().BeNull();
        Resource(InterfaceFont.SizeKey).Should().BeNull();
        (font.Family, font.Size).Should().Be(("Inter", 14.0));
    }

    [AvaloniaFact]
    public void TheThemesFont_HasTheColourEmojiFontAndTheDefaultAfterIt()
    {
        var font = Font();
        font.Apply(new ThemeFont("Fira Sans", 13), null, null);

        Resource(InterfaceFont.FamilyKey).Should().Be(new FontFamily($"Fira Sans, {IconPresenter.EmojiFontName}, $Default"));
        Resource(InterfaceFont.SizeKey).Should().Be(13.0);
        (font.Family, font.Size).Should().Be(("Fira Sans", 13.0));
    }

    [AvaloniaFact]
    public void TheUsersChoice_WinsOverTheThemes_PartByPart()
    {
        var font = Font();

        font.Apply(new ThemeFont("Fira Sans", 13), "Ubuntu", null);
        (font.Family, font.Size).Should().Be(("Ubuntu", 13.0));

        font.Apply(new ThemeFont("Fira Sans", 13), null, 16);
        (font.Family, font.Size).Should().Be(("Fira Sans", 16.0));

        font.Apply(new ThemeFont("Fira Sans", 13), "Inter", 14);
        (font.Family, font.Size).Should().Be(("Inter", 14.0), "choosing the default is a choice too");
        Resource(InterfaceFont.FamilyKey).Should().BeNull();
    }

    [AvaloniaFact]
    public void AFontThatIsntInstalled_FallsBackToTheNextChoice_WithALogLine()
    {
        var font = Font();

        font.Apply(new ThemeFont("Gone Sans", null), null, null);
        font.Family.Should().Be("Inter");
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("Gone Sans").And.Contain("the theme's");

        font.Apply(new ThemeFont("Fira Sans", null), "Gone Sans", null);
        font.Family.Should().Be("Fira Sans", "the user's font has gone, so the theme's is next");
    }

    [AvaloniaFact]
    public void ASavedSizeOutOfRange_IsIgnored()
    {
        var font = Font();
        font.Apply(new ThemeFont(null, 12), null, 40);

        font.Size.Should().Be(12);
    }

    [AvaloniaFact]
    public void OpenWindows_FollowAChange_AndIconsKeepTheirOwnFont()
    {
        var font = Font();
        var label = new TextBlock { Text = "Quick Connect" };
        var button = new Button { Content = "Connect" };
        var icon = new IconPresenter { FallbackText = "⚡" };
        var window = new Window { Content = new StackPanel { Children = { label, button, icon } } };
        window.Show();

        font.Apply(new ThemeFont("Fira Sans", 15), null, null);
        Dispatcher.UIThread.RunJobs();
        label.FontFamily.Should().Be(InterfaceFont.FontFamilyFor("Fira Sans"));
        button.FontSize.Should().Be(15);
        var glyph = icon.GetVisualDescendants().OfType<TextBlock>().Single();
        glyph.FontFamily.Should().Be(IconPresenter.GlyphFontFamily, "icons keep their own fonts (issue #514)");

        // And back, as on switching to the default theme.
        font.Apply(null, null, null);
        Dispatcher.UIThread.RunJobs();
        label.FontFamily.Should().Be(InterfaceFont.FontFamilyFor("Inter"));
        button.FontSize.Should().Be(14);
        window.Close();
    }

    /// <summary>Counts its layouts. Its own font and size don't change, so only a forced layout measures it again.</summary>
    private sealed class MeasureCounter : Control
    {
        public int Measures { get; private set; }

        protected override Size MeasureOverride(Size availableSize)
        {
            Measures++;
            return new Size(10, 10);
        }
    }

    [AvaloniaFact]
    public void AChange_LaysOutOpenWindowsAgain()
    {
        var counter = new MeasureCounter();
        var window = new Window { Content = counter };
        var font = new InterfaceFont(FluentApp(), _installed.Contains, _log, () => [window]);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var before = counter.Measures;

        font.Apply(new ThemeFont("Fira Sans", 15), null, null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        counter.Measures.Should().BeGreaterThan(before, "a control can keep the size it measured in the old font");

        before = counter.Measures;
        font.Apply(new ThemeFont("Fira Sans", 15), null, null);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        counter.Measures.Should().Be(before, "nothing changed");
        window.Close();
    }

    [AvaloniaFact]
    public void TheThemeManager_TakesTheFontWithTheTheme()
    {
        var app = FluentApp();
        var withFont = Load(WithFonts("""{ "ui": { "family": "Ubuntu", "size": 12 } }"""), _log)!;
        var themes = new ThemeManager(app, [.. BuiltInThemes.Load(Base(), _log), withFont], () => true);
        var font = Font();
        themes.Changed += (_, _) => font.Apply(themes.Current.Font, null, null);

        themes.Apply("mine", ThemeManager.Dark);
        (font.Family, font.Size).Should().Be(("Ubuntu", 12.0));
        themes.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        (font.Family, font.Size).Should().Be(("Inter", 14.0));
    }

    // --- The window and the menu ---

    private static InterfaceFontWindow Window(ThemeFont? themeFont, string? family, double? size, List<(string?, double?)> saved) =>
        new(themeFont, family, size, ["Fira Sans", "Inter", "Ubuntu"], (f, s) => saved.Add((f, s)));

    /// <summary>Shows the window, and lets it add the installed fonts, which it does once it is up.</summary>
    private static void Open(Window window)
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void TheWindow_StartsOnMatchTheme_AndSavesNullForIt()
    {
        var saved = new List<(string?, double?)>();
        var window = Window(new ThemeFont("Fira Sans", 13), null, null, saved);
        Open(window);

        var families = window.FindControl<ComboBox>("FamilyCombo")!;
        var sizes = window.FindControl<ComboBox>("SizeCombo")!;
        families.Items.Select(i => i!.ToString()).Should().Equal(
            "Match theme (Fira Sans)", "Inter (built in)", "Fira Sans", "Ubuntu");
        sizes.Items.Select(i => i!.ToString()).Should().Equal("Match theme (13)", "11", "12", "13", "14", "15", "16");
        families.SelectedIndex.Should().Be(0);
        sizes.SelectedIndex.Should().Be(0);
        window.FindControl<TextBlock>("ThemeFontNote")!.IsVisible.Should().BeFalse("the theme's font is installed");

        Click(window, "Save");
        saved.Should().Equal((null, null));
    }

    [AvaloniaFact]
    public void TheWindow_ShowsAndSavesTheUsersChoice()
    {
        var saved = new List<(string?, double?)>();
        var window = Window(null, "ubuntu", 15, saved);
        window.Show();
        window.SelectedFamily.Should().Be("Ubuntu", "the saved font is there before the other installed ones");
        Dispatcher.UIThread.RunJobs();
        window.FindControl<ComboBox>("FamilyCombo")!.Items.Should().HaveCount(4, "Ubuntu is listed once");

        window.SelectedFamily.Should().Be("Ubuntu");
        window.SelectedSize.Should().Be(15);
        window.FindControl<ComboBox>("SizeCombo")!.SelectedIndex = 1;
        window.FindControl<TextBlock>("Preview")!.FontSize.Should().Be(11);

        Click(window, "Save");
        saved.Should().Equal(("Ubuntu", 11.0));
    }

    [AvaloniaFact]
    public void TheWindow_PreviewsTheFontInUse_WhenTheThemesIsntInstalled()
    {
        var window = Window(new ThemeFont("Georgia", 16), null, null, []);
        Open(window);

        window.FindControl<ComboBox>("FamilyCombo")!.SelectedItem!.ToString().Should().Be("Match theme (Georgia)");
        var note = window.FindControl<TextBlock>("ThemeFontNote")!;
        note.IsVisible.Should().BeTrue("the list is too narrow to say it");
        note.Text.Should().Contain("Georgia").And.Contain("isn't installed");
        window.PreviewFamily.Should().Be("Inter", "the app uses Inter then, and a missing font isn't asked for");

        window.FindControl<ComboBox>("FamilyCombo")!.SelectedIndex = 2; // Fira Sans
        window.PreviewFamily.Should().Be("Fira Sans");
        window.Close();
    }

    [AvaloniaFact]
    public void TheWindow_KeepsASavedFontThatIsntInstalled()
    {
        var saved = new List<(string?, double?)>();
        var window = Window(null, "Gone Sans", null, saved);
        Open(window);

        window.FindControl<ComboBox>("FamilyCombo")!.SelectedItem!.ToString().Should().Be("Gone Sans (not installed)");
        Click(window, "Cancel");
        saved.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void InterfaceFont_IsLastInTheThemeMenuAndInThePalette()
    {
        var opened = 0;
        var root = new MenuItem();
        var themes = new ThemeManager(FluentApp(), BuiltInThemes.Load(Base(), _log), () => true);
        var menu = new ThemeMenu(root, themes, _ => { }, _ => { }, () => { }, () => opened++);

        ((MenuItem)root.Items[^2]!).Header.Should().Be("_Manage Themes…");
        var item = (MenuItem)root.Items[^1]!;
        item.Header.Should().Be("Interface _Font…");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.PaletteCommands().Single(c => c.Title == "Interface Font…").Execute();

        opened.Should().Be(2);
    }

    private static void Click(Window window, string content) =>
        window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == content)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
