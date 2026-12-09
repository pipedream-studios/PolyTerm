using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Themes from the data folder (issue #561): which load, and adding and removing them while the app runs.</summary>
public sealed class InstalledThemesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "polyterm-themes-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private ThemeManager? _manager;

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager?.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static string Coloured(string id, string chrome = "#202040", string icons = "classic") =>
        ThemeTestHost.Theme(dark: $$""" "colors": { "Fluent.ChromeBackground": "{{chrome}}" } """, id: id, icons: icons);

    private void Install(string folderName, string? json, string? icons = null)
    {
        var path = Directory.CreateDirectory(Path.Combine(_folder, folderName)).FullName;
        if (json is not null) File.WriteAllText(Path.Combine(path, "theme.json"), json);
        if (icons is not null) File.WriteAllText(Path.Combine(path, "icons.json"), icons);
    }

    private InstalledThemes Installed() => new(_folder, ThemeTestHost.Base(), _logger);

    private ThemeManager Manager()
    {
        var app = ThemeTestHost.FluentApp();
        return _manager = new ThemeManager(app, BuiltInThemes.Load(ThemeBase.FromApplication(app), _logger), () => true);
    }

    private static ThemeDefinition Parse(string json) => ThemeTestHost.Load(json, new ListLogger())!;

    private static Color Resource(string key)
    {
        Dispatcher.UIThread.RunJobs();
        var app = Application.Current!;
        app.TryGetResource(key, app.ActualThemeVariant, out var value).Should().BeTrue();
        return ((ISolidColorBrush)value!).Color;
    }

    private static Color Chrome => Resource("SystemControlBackgroundChromeMediumBrush");

    [AvaloniaFact]
    public void WithNoFolder_ThereAreNone_AndNothingIsLogged()
    {
        Installed().Load().Should().BeEmpty();
        _logger.Entries.Should().BeEmpty();
        Directory.Exists(_folder).Should().BeFalse("looking for themes doesn't make the folder");
    }

    [AvaloniaFact]
    public void GoodThemesLoadByName_WithTheirOwnIcons_AndBadOnesAreLeftOut()
    {
        Install("a-theme", Coloured("a-theme").Replace("\"name\": \"a-theme\"", "\"name\": \"Zebra\""));
        Install("b-theme", Coloured("b-theme", icons: "./icons.json"),
            """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "paths": ["M1 1h2"] } } }""");
        Install("broken", "{ not json");
        Install("empty", null);
        Install("other-name", Coloured("not-the-folder"));
        Install("polyterm", Coloured("polyterm"));
        Install("Upper", Coloured("Upper"));
        Install(".git", null);

        var themes = Installed().Load();

        themes.Select(t => t.Name).Should().Equal("b-theme", "Zebra");
        themes[0].Icons!.Id.Should().Be("own");
        _logger.Warnings.Should().HaveCount(5, "each refused theme says why, and .git isn't a theme");
    }

    [Theory]
    [InlineData("my-theme-2", true)]
    [InlineData("com10", true)]
    [InlineData("", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("My-Theme", false)]
    [InlineData("thémé", false)]
    [InlineData("polyterm", false)]
    [InlineData("con", false)]
    [InlineData("lpt1", false)]
    public void AnId_HasToBeSafeAsAFolderName_AndNotABuiltInOne(string id, bool allowed) =>
        (InstalledThemes.WhyNotAnId(id) is null).Should().Be(allowed);

    [Fact]
    public void AnOverlongId_IsRefused() =>
        InstalledThemes.WhyNotAnId(new string('a', InstalledThemes.MaxIdLength + 1)).Should().NotBeNull();

    [AvaloniaFact]
    public void TextAboutTheTheme_IsRead_AndTextWithHiddenCharactersIsNot()
    {
        var json = Coloured("mine").Replace("\"name\": \"mine\"",
            "\"name\": \"Bad\\u202Ename\", \"author\": \"Someone\", \"license\": \"MIT\", \"description\": \"Line\\nbreak\"");

        var theme = ThemeTestHost.Load(json, _logger)!;

        theme.Name.Should().Be("mine", "the ID stands in for a name that can't be used");
        theme.Author.Should().Be("Someone");
        theme.License.Should().Be("MIT");
        theme.Description.Should().BeNull();
        _logger.Entries.Should().HaveCount(2);
    }

    [AvaloniaFact]
    public void AThemeLoadedWhileAnotherIsInUse_IsCheckedAgainstTheSameBase()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        (Color?, Color?)[] Read() => [.. ThemeBase.FluentNames.Keys.Select(n => (baseColors.Get(n, true), baseColors.Get(n, false)))];
        var before = Read();

        var manager = Manager();
        manager.Add(Parse(Coloured("mine")));
        manager.Apply("mine", ThemeManager.Dark);
        Dispatcher.UIThread.RunJobs();

        Read().Should().Equal(before);
    }

    [AvaloniaFact]
    public void AddingReplacingAndRemoving_ShowsAtOnce()
    {
        var manager = Manager();
        var app = Application.Current!;
        manager.Apply("polyterm", ThemeManager.Dark);
        var stock = Chrome;
        var dictionaries = app.Resources.ThemeDictionaries.Count;

        manager.Add(Parse(Coloured("mine")));
        Chrome.Should().Be(stock, "adding a theme doesn't choose it");
        manager.Apply("mine", ThemeManager.Dark);
        Chrome.Should().Be(Color.Parse("#202040"));

        manager.Add(Parse(Coloured("mine", "#402020")));
        Chrome.Should().Be(Color.Parse("#402020"), "the theme in use was replaced");
        Resource("MenuFlyoutPresenterBackground").Should().Be(Color.Parse("#402020"), "Fluent's own controls follow");
        manager.Themes.Count(t => t.Id == "mine").Should().Be(1);

        manager.Remove("mine").Should().BeTrue();
        manager.Current.Id.Should().Be("polyterm");
        manager.Appearance.Should().Be(ThemeManager.Dark);
        Chrome.Should().Be(stock);
        app.Resources.ThemeDictionaries.Should().HaveCount(dictionaries, "nothing of the theme is left behind");
    }

    [AvaloniaFact]
    public void BuiltInThemes_CantBeReplacedOrRemoved()
    {
        var manager = Manager();

        manager.Invoking(m => m.Add(Parse(Coloured("polyterm")))).Should().Throw<ArgumentException>();
        manager.Remove("polyterm").Should().BeFalse();
        manager.Remove("no-such-theme").Should().BeFalse();

        manager.Themes.Select(t => t.Id).Should().Equal(BuiltInThemes.Ids);
    }

    [AvaloniaFact]
    public void AThemeThatWasBuiltIn_ShowsTheDefaultUntilInstalled_ThenTheSavedChoiceFindsIt()
    {
        // Issue #526 moved Nord to the themes repository. Someone who had chosen it still has "nord" saved.
        var manager = Manager();
        manager.Apply("nord", ThemeManager.Dark);
        manager.Current.Id.Should().Be(BuiltInThemes.DefaultId);

        Install("nord", Coloured("nord"));
        manager.Add(Installed().Load().Single());
        manager.Apply("nord", ThemeManager.Dark);

        manager.Current.Id.Should().Be("nord");
    }

    [AvaloniaFact]
    public void TheMenus_ListInstalledThemesUnderTheBuiltInOnes_AndFollowChanges()
    {
        var manager = Manager();
        manager.Apply("polyterm", ThemeManager.FollowSystem);
        var root = new MenuItem { Header = "_Theme" };
        var menu = new ThemeMenu(root, manager, id => manager.Apply(id, manager.Appearance), _ => { });
        manager.Changed += (_, _) => menu.Refresh();
        var native = NativeMenuMirror.Build(new Menu { Items = { new MenuItem { Header = "_View", Items = { root } } } });
        var submenu = ((NativeMenuItem)((NativeMenuItem)native.Items[0]).Menu!.Items[0]).Menu!;
        IEnumerable<string?> Listed() => submenu.Items.Select(i => i is NativeMenuItemSeparator ? "-" : ((NativeMenuItem)i).Header);
        string?[] builtIn = ["PolyTerm"];
        string?[] choices = ["-", "Dark", "Light", "System Default"];

        manager.Add(Parse(Coloured("zed")));
        manager.Add(Parse(Coloured("alpha")));

        Listed().Should().Equal([.. builtIn, "-", "alpha", "zed", .. choices]);
        menu.PaletteCommands().Select(c => c.Title).Should().EndWith(["Theme: alpha", "Theme: zed"]);

        var zed = submenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "zed");
        ((INativeMenuItemExporterEventsImplBridge)zed).RaiseClicked();
        manager.Current.Id.Should().Be("zed");
        zed.IsChecked.Should().BeTrue();

        manager.Remove("zed");
        manager.Remove("alpha");
        Listed().Should().Equal([.. builtIn, .. choices]);
        submenu.Items.OfType<NativeMenuItem>().Where(i => i.IsChecked).Select(i => i.Header)
            .Should().Equal("PolyTerm", "System Default");
    }

    [AvaloniaFact]
    public void AnOversizedIconPath_StaysInsideItsIcon()
    {
        var theme = ThemeTestHost.Load(Coloured("mine", icons: "./icons.json"), _logger,
            """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "paths": ["M-9000 -9000H9000V9000H-9000Z"] } } }""")!;
        IconLibrary.Use(theme.Icons);
        var icon = new IconPresenter { IconId = "tree.folder", Size = 16 };
        var window = new Window { Content = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Children = { icon } } };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        icon.Bounds.Width.Should().Be(16, "it takes no more room than any icon");
        icon.Child!.Bounds.Size.Should().Be(new Size(16, 16));
        icon.Child.ClipToBounds.Should().BeTrue("so nothing is drawn outside that");
        window.Close();
    }
}
