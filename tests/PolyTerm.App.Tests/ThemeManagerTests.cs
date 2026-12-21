using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Actions;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// <see cref="ThemeManager"/> and <see cref="ThemeMenu"/> (issue #452): switching while the app runs, what
/// rendered controls then look like, and themes' icon colours.
/// </summary>
public sealed class ThemeManagerTests : IDisposable
{
    private bool _systemIsDark = true;
    private ThemeManager? _manager;

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager?.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
    }

    private static Color Hex(uint rgb) => new(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    private static Color ColorOf(IBrush? brush) => ((ISolidColorBrush)brush!).Color;

    /// <summary>The built-in and test themes, and any extra ones given as theme file text.</summary>
    private ThemeManager Manager(params string[] extraThemes)
    {
        var app = ThemeTestHost.FluentApp();
        var themes = ThemeTestHost.BuiltInAndTestThemes(ThemeBase.FromApplication(app), new ListLogger());
        themes.AddRange(extraThemes.Select(json => ThemeTestHost.Load(json, new ListLogger())!));
        return _manager = new ThemeManager(app, themes, () => _systemIsDark);
    }

    /// <summary>The colour behind a Fluent resource, as it is in the theme in use.</summary>
    private static Color Fluent(string key)
    {
        var app = Application.Current!;
        app.TryGetResource(key, app.ActualThemeVariant, out var value).Should().BeTrue($"Fluent has {key}");
        return ColorOf((IBrush)value!);
    }

    /// <summary>
    /// What Fluent's own controls draw on, and what they draw on it. Menus and pop-ups come up in windows of
    /// their own, which a test can't capture, so what they are painted with is looked up instead.
    /// </summary>
    private static readonly string[] s_fluentSurfaces =
    [
        "MenuFlyoutPresenterBackground", "ComboBoxDropDownBackground", "ToolTipBackground", "FlyoutPresenterBackground",
        "ButtonBackground", "TextControlBackground", "TextControlBackgroundFocused",
    ];

    /// <summary>Dark and Light variants that differ, with one icon coloured differently in each.</summary>
    private static string TwoColourTheme => ThemeTestHost.Theme(
        dark: """
            "colors": { "Fluent.ChromeBackground": "#202040", "Fluent.Accent": "#FF8800" },
            "iconColors": { "tree.folder": "#FFCC00", "action.recording.start": "#00FF88", "action.connection.new": "#FFCC00" }
            """,
        light: """
            "colors": { "Fluent.ChromeBackground": "#E0E0FF" },
            "iconColors": { "tree.folder": "#664400" }
            """,
        id: "duo", icons: "lucide");

    /// <summary>A window with controls that take their colours the ways the app's views do.</summary>
    private sealed class Probe
    {
        public Window Window { get; }
        public Border Chrome { get; } = new();
        public Border Recording { get; } = new();
        public CheckBox CheckBox { get; } = new() { IsChecked = true, Content = "x" };
        public ListBox List { get; } = new() { ItemsSource = new[] { "a" } };
        public IconPresenter Icon { get; }

        public Probe(string iconId = "tree.folder")
        {
            Icon = new IconPresenter { IconId = iconId };
            Chrome.Bind(Border.BackgroundProperty, Chrome.GetResourceObservable("SystemControlBackgroundChromeMediumBrush"));
            Recording.Bind(Border.BackgroundProperty, Recording.GetResourceObservable("PolyTerm.Recording.Active"));
            Window = new Window { Content = new StackPanel { Children = { Chrome, Recording, CheckBox, List, Icon } } };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public Color Accent => ColorOf(CheckBox.GetVisualDescendants().OfType<Border>()
            .Single(b => b.Name == "NormalRectangle").Background);

        public Color IconStroke => ColorOf(Icon.GetVisualDescendants().OfType<Shape>().First().Stroke);

        public Color Text => ColorOf(Icon.Foreground);
    }

    private static void Apply(ThemeManager manager, string id, string appearance)
    {
        manager.Apply(id, appearance);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void TheDefaultTheme_UsesAvaloniasOwnVariants()
    {
        var manager = Manager();
        var app = Application.Current!;

        Apply(manager, "polyterm", "Default");
        app.RequestedThemeVariant.Should().Be(ThemeVariant.Default, "Avalonia then follows the system itself");
        Apply(manager, "polyterm", "Light");
        app.RequestedThemeVariant.Should().Be(ThemeVariant.Light);
        Apply(manager, "polyterm-outline", "Dark");
        app.RequestedThemeVariant.Should().Be(ThemeVariant.Dark);
        IconLibrary.Current!.Id.Should().Be("lucide");
    }

    [AvaloniaFact]
    public void SwitchingThroughTheThemes_RecoloursWhatIsOnScreen_AndBack()
    {
        var manager = Manager();
        var probe = new Probe();
        Apply(manager, "polyterm", "Dark");
        var (chrome, recording, accent) = (ColorOf(probe.Chrome.Background), ColorOf(probe.Recording.Background), probe.Accent);
        var list = ColorOf(probe.List.Background);

        Apply(manager, "nord", "Dark");
        ColorOf(probe.List.Background).Should().Be(Hex(0x2E3440), "a list takes the theme's panel colour");
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0x3B4252));
        ColorOf(probe.Recording.Background).Should().Be(Hex(0xD9848C));
        probe.Accent.Should().Be(Hex(0x5E81AC), "Fluent's own controls take the theme's accent");

        Apply(manager, "solarized-light", "Dark");
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0xEEE8D5));
        ColorOf(probe.Recording.Background).Should().Be(Hex(0xDC322F));
        probe.Accent.Should().Be(Hex(0x1D6FA9));
        probe.Window.ActualThemeVariant.InheritVariant.Should().Be(ThemeVariant.Light, "so Fluent draws its Light controls");

        Apply(manager, "polyterm-outline", "Dark");
        Apply(manager, "polyterm", "Dark");
        ColorOf(probe.Chrome.Background).Should().Be(chrome);
        ColorOf(probe.Recording.Background).Should().Be(recording);
        probe.Accent.Should().Be(accent, "the accent goes back too");
        ColorOf(probe.List.Background).Should().Be(list);
        probe.Window.Close();
    }

    [AvaloniaFact]
    public void FluentsOwnControls_TakeTheThemesColours_AndTheDefaultKeepsFluentsOwn()
    {
        var manager = Manager();
        Apply(manager, "polyterm", "Dark");
        var stock = s_fluentSurfaces.ToDictionary(key => key, Fluent);
        var stockText = Fluent("SystemControlForegroundBaseHighBrush");

        Apply(manager, "nord", "Dark");
        Fluent("MenuFlyoutPresenterBackground").Should().Be(Hex(0x3B4252), "menus take the toolbar colour");
        Fluent("ComboBoxDropDownBackground").Should().Be(Hex(0x3B4252));
        Fluent("ToolTipBackground").Should().Be(Hex(0x3B4252));
        Fluent("SystemRegionBrush").Should().Be(Hex(0x2E3440));
        Application.Current!.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().Should().ContainSingle();

        Apply(manager, "solarized-light", "Light");
        Fluent("MenuFlyoutPresenterBackground").Should().Be(Hex(0xEEE8D5));
        Fluent("ComboBoxDropDownBackground").Should().Be(Hex(0xEEE8D5));

        // Back to the default theme, in Dark and in Light, and the control colours are Fluent's again.
        Apply(manager, "polyterm", "Dark");
        foreach (var (key, color) in stock) Fluent(key).Should().Be(color, key);
        Fluent("SystemControlForegroundBaseHighBrush").Should().Be(stockText);
        Application.Current.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().Should().ContainSingle();

        Apply(manager, "polyterm", "Light");
        Fluent("MenuFlyoutPresenterBackground").Should().NotBe(Hex(0xEEE8D5));
    }

    [AvaloniaFact]
    public void InEveryBuiltInTheme_FluentsControlsCanBeRead()
    {
        var manager = Manager();
        var problems = new List<string>();
        foreach (var theme in manager.Themes)
        {
            foreach (var appearance in new[] { ThemeManager.Dark, ThemeManager.Light })
            {
                Apply(manager, theme.Id, appearance);
                var text = Fluent("SystemControlForegroundBaseHighBrush");
                var window = Fluent("SystemRegionBrush");
                foreach (var key in s_fluentSurfaces)
                {
                    // Translucent fills, such as a button's, show the window through them.
                    var surface = ColorContrast.Over(Fluent(key), window);
                    var ratio = ColorContrast.Ratio(text, surface);
                    if (ratio < ColorContrast.Text) problems.Add($"{theme.Id}/{appearance}: text on {key} is {ratio:0.0}:1");
                }
            }
        }
        problems.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void AThemeThatOnlySetsTheAccent_KeepsFluentsOwnColours()
    {
        var manager = Manager(ThemeTestHost.Theme(dark: "\"colors\": { \"Fluent.Accent\": \"#FF8800\" }", id: "accent-only"));
        Apply(manager, "polyterm", "Dark");
        var menu = Fluent("MenuFlyoutPresenterBackground");

        Apply(manager, "accent-only", "Dark");
        Fluent("MenuFlyoutPresenterBackground").Should().Be(menu);
        Application.Current!.Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().Should().ContainSingle();
    }

    [AvaloniaFact]
    public void AThemeWithBothVariants_ObeysTheChoice_AndFollowsTheSystem()
    {
        var manager = Manager(TwoColourTheme);
        var probe = new Probe();

        Apply(manager, "duo", "Light");
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0xE0E0FF));
        Apply(manager, "duo", "Dark");
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0x202040));

        _systemIsDark = false;
        manager.SystemColoursChanged();
        Dispatcher.UIThread.RunJobs();
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0x202040), "Dark was chosen, so the system doesn't matter");

        Apply(manager, "duo", "Default");
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0xE0E0FF));
        _systemIsDark = true;
        manager.SystemColoursChanged();
        Dispatcher.UIThread.RunJobs();
        ColorOf(probe.Chrome.Background).Should().Be(Hex(0x202040));
        probe.Window.Close();
    }

    [AvaloniaFact]
    public void AThemeWithOneVariant_ShowsIt_WhateverIsChosen()
    {
        var manager = Manager();
        _systemIsDark = false;

        foreach (var appearance in new[] { "Light", "Default", "Dark" })
        {
            Apply(manager, "nord", appearance);
            Application.Current!.RequestedThemeVariant!.InheritVariant.Should().Be(ThemeVariant.Dark, appearance);
            manager.Appearance.Should().Be(appearance, "the choice is kept for other themes");
        }
    }

    [AvaloniaTheory]
    [InlineData("no-such-theme")]
    [InlineData("")]
    [InlineData(null)]
    public void AnUnknownTheme_FallsBackToTheDefault(string? id)
    {
        var manager = Manager();

        manager.Apply(id, "nonsense");

        manager.Current.Id.Should().Be("polyterm");
        manager.Appearance.Should().Be("Default", "an unknown choice follows the system");
    }

    [AvaloniaFact]
    public void SuggestedTerminalScheme_IsTheOneOfTheVariantOnShow()
    {
        var manager = Manager(ThemeTestHost.Theme(
            dark: """ "suggestedTerminalScheme": "Nord" """, light: """ "suggestedTerminalScheme": "Tango Light" """));

        manager.Apply("polyterm", "Dark");
        manager.SuggestedTerminalScheme.Should().BeNull("the default theme suggests none");

        manager.Apply("mine", "Dark");
        manager.SuggestedTerminalScheme.Should().Be("Nord");
        manager.Apply("mine", "Light");
        manager.SuggestedTerminalScheme.Should().Be("Tango Light");

        _systemIsDark = true;
        manager.Apply("mine", ThemeManager.FollowSystem);
        manager.SuggestedTerminalScheme.Should().Be("Nord");
        _systemIsDark = false;
        manager.SuggestedTerminalScheme.Should().Be("Tango Light", "it follows the system as that changes");
    }

    [AvaloniaFact]
    public void ASuggestedInstalledScheme_IsUsedOnceInstalled_ForEachVariantAsItIsSwitchedTo()
    {
        var manager = Manager(ThemeTestHost.Theme(
            dark: """ "suggestedTerminalScheme": "Prism Dark" """, light: """ "suggestedTerminalScheme": "Prism Light" """));
        var prismDark = TerminalSchemeTests.Scheme("Prism Dark", "prism-dark");
        var prismLight = TerminalSchemeTests.Scheme("Prism Light", "prism-light");
        var original = App.TerminalSchemes;
        var raised = 0;
        EventHandler count = (_, _) => raised++;
        App.TerminalSchemesChanged += count;
        try
        {
            // What a terminal with no scheme of its own shows (issue #674).
            Terminal().Name.Should().Be(TerminalColorScheme.DefaultName, "nothing is installed yet");

            manager.Apply("mine", "Dark");
            manager.SuggestedTerminalScheme.Should().Be("Prism Dark", "the theme keeps the name of a scheme that isn't installed");
            Terminal().Name.Should().Be(TerminalColorScheme.DefaultName, "nothing is installed yet");

            App.SetTerminalSchemes(new TerminalSchemes([prismDark]));
            raised.Should().Be(1);
            Terminal().Should().BeSameAs(prismDark);

            manager.Apply("mine", "Light");
            Terminal().Name.Should().Be(TerminalColorScheme.DefaultName, "the Light variant's scheme isn't installed");

            App.SetTerminalSchemes(new TerminalSchemes([prismDark, prismLight]));
            Terminal().Should().BeSameAs(prismLight);
            manager.Apply("mine", "Dark");
            Terminal().Should().BeSameAs(prismDark);

            App.SetTerminalSchemes(TerminalSchemes.BuiltInOnly);
            Terminal().Name.Should().Be(TerminalColorScheme.DefaultName, "once it is removed");
        }
        finally
        {
            App.TerminalSchemesChanged -= count;
            App.TerminalSchemes = original;
        }

        TerminalColorScheme Terminal() =>
            SessionSurfaceTemplateSelector.ResolveColorScheme(null, null, manager.SuggestedTerminalScheme);
    }

    [AvaloniaFact]
    public void SuggestedTerminalScheme_OfAOneVariantTheme_IsThatVariantsWhateverTheChoice()
    {
        var manager = Manager();

        manager.Apply("nord", "Light");
        manager.SuggestedTerminalScheme.Should().Be("Nord");
        manager.Apply("solarized-light", "Dark");
        manager.SuggestedTerminalScheme.Should().Be("Solarized Light");
    }

    [AvaloniaFact]
    public void EachSwitch_LogsTheThemeAndIconSet_AtInformation()
    {
        var logger = new ListLogger();
        var app = ThemeTestHost.FluentApp();
        _manager = new ThemeManager(app, ThemeTestHost.BuiltInAndTestThemes(ThemeBase.FromApplication(app), new ListLogger()),
            () => _systemIsDark, logger);

        _manager.Apply("nord", ThemeManager.FollowSystem);
        _manager.Apply(BuiltInThemes.DefaultId, "Dark");

        logger.Entries.Should().Equal(
            (LogLevel.Information, "Theme nord (Default) in use, with the lucide icon set."),
            (LogLevel.Information, "Theme polyterm (Dark) in use, with the classic icon set."));
    }

    [AvaloniaFact]
    public void WithNoThemesAtAll_ThereIsStillADefault()
    {
        var manager = new ThemeManager(ThemeTestHost.FluentApp(), [], () => true);

        manager.Apply("nord", "Dark");

        manager.Current.Id.Should().Be("polyterm");
        Application.Current!.RequestedThemeVariant.Should().Be(ThemeVariant.Dark);
    }

    [AvaloniaFact]
    public void IconColours_ShowOnDrawnIcons_AndChangeWithThemeAndVariant()
    {
        var manager = Manager(TwoColourTheme);
        var probe = new Probe();

        Apply(manager, "duo", "Dark");
        probe.IconStroke.Should().Be(Hex(0xFFCC00));
        Apply(manager, "duo", "Light");
        probe.IconStroke.Should().Be(Hex(0x664400));
        Apply(manager, "polyterm-outline", "Light");
        probe.IconStroke.Should().Be(probe.Text, "an icon with no colour of its own takes the text colour");
        Apply(manager, "duo", "Dark");
        probe.IconStroke.Should().Be(Hex(0xFFCC00));
        probe.Window.Close();
    }

    [AvaloniaFact]
    public void IconColour_FollowsTheIconId()
    {
        var manager = Manager(TwoColourTheme);
        var probe = new Probe("tree.adhoc");
        Apply(manager, "duo", "Dark");
        probe.IconStroke.Should().Be(probe.Text);

        probe.Icon.IconId = "tree.folder";
        Dispatcher.UIThread.RunJobs();
        probe.IconStroke.Should().Be(Hex(0xFFCC00));

        probe.Icon.IconId = "tree.adhoc";
        Dispatcher.UIThread.RunJobs();
        probe.IconStroke.Should().Be(probe.Text);
        probe.Window.Close();
    }

    [AvaloniaFact]
    public void IconColour_AlsoColoursAGlyph_AndClearsAgain()
    {
        var manager = Manager(ThemeTestHost.Theme(dark: """ "iconColors": { "action.sftp.up": "#FFCC00" } """, id: "glyphs"));
        var probe = new Probe("action.sftp.up");
        TextBlock Glyph() => (TextBlock)probe.Icon.Child!;

        Apply(manager, "glyphs", "Dark");
        ColorOf(Glyph().Foreground).Should().Be(Hex(0xFFCC00));

        Apply(manager, "polyterm", "Dark");
        Glyph().IsSet(TextBlock.ForegroundProperty).Should().BeFalse("it goes back to the inherited colour");
        probe.Window.Close();
    }

    [AvaloniaFact]
    public void ADisabledIconWithItsOwnColour_IsFaded_AndOthersAreLeftToTheirButton()
    {
        var manager = Manager(TwoColourTheme);
        var coloured = new IconPresenter { IconId = "tree.folder" };
        var plain = new IconPresenter { IconId = "tree.adhoc" };
        var button = new Button { Content = new StackPanel { Children = { coloured, plain } } };
        var window = new Window { Content = button };
        window.Show();
        Apply(manager, "duo", "Dark");
        coloured.Child!.Opacity.Should().Be(1);

        button.IsEnabled = false;
        Dispatcher.UIThread.RunJobs();
        coloured.Child!.Opacity.Should().BeLessThan(0.5, "its own colour ignores the button's greyed text");
        plain.Child!.Opacity.Should().Be(1, "Fluent's greyed text already shows on this one");

        button.IsEnabled = true;
        Dispatcher.UIThread.RunJobs();
        coloured.Child!.Opacity.Should().Be(1);
        window.Close();
    }

    [AvaloniaFact]
    public void OnTheToolbar_ThemeColourBeatsTheRecordingToken_AndDisabledFadesOnce()
    {
        var manager = Manager(TwoColourTheme);
        var viewModel = ActionTestHost.MakeViewModel();
        var registry = new ActionRegistry(viewModel, new ActionTestHost().Handlers);
        var toolbar = new MainToolbar();
        toolbar.Show(ToolbarLayout.Build(registry, ["action.connection.new", "action.recording.start", "action.recording.toggle"]));
        Apply(manager, "duo", "Dark");
        var window = new Window { Width = 800, Height = 200, Content = toolbar };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var icons = window.GetVisualDescendants().OfType<IconPresenter>().ToList();
        Color Stroke(IconPresenter icon) => ColorOf(icon.GetVisualDescendants().OfType<Shape>().First().Stroke);

        // With no tab, both recording buttons are disabled.
        foreach (var record in icons.Skip(1))
        {
            Stroke(record).Should().Be(Hex(0x00FF88), "the theme's entry wins over PolyTerm.Recording.Active");
            record.IsEffectivelyEnabled.Should().BeFalse();
            record.Opacity.Should().Be(0.35);
            record.Child!.Opacity.Should().Be(1, "fading twice would make it all but invisible");
        }

        Apply(manager, "polyterm-outline", "Dark");
        Stroke(icons[1]).Should().Be(Hex(0xFF4444), "without an entry, Record has the token's colour");
        window.Close();
    }

    [AvaloniaFact]
    public void TheMenu_ListsThemesThenTheChoices_AndTicksWhatIsInUse()
    {
        var manager = Manager();
        manager.Apply("polyterm", "Default");
        var root = new MenuItem { Header = "_Theme" };
        ThemeMenu? menu = null;
        menu = new ThemeMenu(root, manager, id => manager.Apply(id, manager.Appearance),
            appearance => manager.Apply(manager.Current.Id, appearance));
        manager.Changed += (_, _) => menu.Refresh();
        var native = NativeMenuMirror.Build(new Menu { Items = { new MenuItem { Header = "_View", Items = { root } } } });
        var nativeItems = ((NativeMenuItem)((NativeMenuItem)native.Items[0]).Menu!.Items[0]).Menu!.Items.OfType<NativeMenuItem>().Where(i => i is not NativeMenuItemSeparator).ToList();
        IEnumerable<string> Ticked() => nativeItems.Where(i => i.IsChecked).Select(i => i.Header!);
        IEnumerable<string> Enabled() => nativeItems.Where(i => i.IsEnabled).Select(i => i.Header!);
        // As a click in the macOS menu bar arrives: forwarded, without ticking anything itself.
        void ClickNative(string header) =>
            ((INativeMenuItemExporterEventsImplBridge)nativeItems.Single(i => i.Header == header)).RaiseClicked();

        nativeItems.Select(i => i.Header).Should().Equal(
            "PolyTerm", "PolyTerm Outline", "Nord", "Solarized Light", "Dark", "Light", "System Default");
        Ticked().Should().Equal("PolyTerm", "System Default");
        Enabled().Should().HaveCount(7);

        ClickNative("Nord");
        manager.Current.Id.Should().Be("nord");
        Ticked().Should().Equal("Nord", "System Default");
        Enabled().Should().Equal(["PolyTerm", "PolyTerm Outline", "Nord", "Solarized Light"],
            "a theme with one variant has no Dark or Light choice");

        ClickNative("PolyTerm Outline");
        ClickNative("Light");
        manager.Appearance.Should().Be("Light");
        Ticked().Should().Equal("PolyTerm Outline", "Light");
        Enabled().Should().HaveCount(7);

        ClickNative("Light");
        Ticked().Should().Equal(["PolyTerm Outline", "Light"], "choosing what is already chosen leaves it ticked");
    }

    [AvaloniaFact]
    public void ThePalette_HasAnEntryForEachTheme()
    {
        var chosen = new List<string>();
        var menu = new ThemeMenu(new MenuItem(), Manager(), chosen.Add, _ => { });

        var commands = menu.PaletteCommands().ToList();
        commands.Select(c => c.Title).Should().Equal(
            "Theme: PolyTerm", "Theme: PolyTerm Outline", "Theme: Nord", "Theme: Solarized Light");
        commands[2].Execute();

        chosen.Should().Equal("nord");
    }
}
