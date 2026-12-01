using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// THROWAWAY spike tests for #440/#441 (theming). Not for merging: they check what Avalonia 12.2.0
/// actually does, so the recommendation rests on the real library rather than its docs.
/// </summary>
public sealed class SpikeThemingTests
{
    private static ITestOutputHelper? Out => TestContext.Current.TestOutputHelper;

    private static Application AppWithFluent()
    {
        var app = Application.Current!;
        if (!app.Styles.OfType<FluentTheme>().Any())
            app.Styles.Add(new FluentTheme());
        return app;
    }

    // Every theme key PolyTerm's XAML uses today (grep of DynamicResource on main c1a06fa).
    public static TheoryData<string> UsedKeys => new()
    {
        "SystemControlForegroundBaseMediumBrush",
        "SystemControlBackgroundBaseMediumBrush",
        "SystemControlForegroundAccentBrush",
        "SystemControlBackgroundChromeMediumBrush",
        "SystemControlBackgroundAltHighBrush",
        "SystemAccentColor",
        // Candidates a token layer might map to:
        "SystemErrorTextColor",
        "ControlCornerRadius",
        "SystemFillColorCritical",
        "TextFillColorSecondaryBrush",
    };

    [AvaloniaTheory]
    [MemberData(nameof(UsedKeys))]
    public void Key_resolves_in_dark_and_light(string key)
    {
        var app = AppWithFluent();
        var dark  = app.TryGetResource(key, ThemeVariant.Dark,  out var d) ? d : null;
        var light = app.TryGetResource(key, ThemeVariant.Light, out var l) ? l : null;
        Out?.WriteLine($"SPIKE {key}: dark={Describe(dark)} light={Describe(light)}");
    }

    [AvaloniaFact]
    public void Custom_variant_inherits_dark_overrides_one_key_and_switches_at_runtime()
    {
        var app = AppWithFluent();
        var spike = new ThemeVariant("Spike", ThemeVariant.Dark);

        // Built in code from data, as a user theme would be: no XAML involved.
        var json = """{ "formatVersion": 1, "base": "Dark", "colors": { "Toolbar.Background": "#FF2E3440", "SystemControlBackgroundChromeMediumBrush": "#FF3B4252" } }""";
        var dict = new ResourceDictionary();
        using (var doc = JsonDocument.Parse(json))
            foreach (var p in doc.RootElement.GetProperty("colors").EnumerateObject())
                dict[p.Name] = new SolidColorBrush(Color.Parse(p.Value.GetString()!));
        app.Resources.ThemeDictionaries[spike] = dict;

        var border = new Border();
        border[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("Toolbar.Background");
        var chrome = new Border();
        chrome[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemControlBackgroundChromeMediumBrush");
        var inherited = new Border();
        inherited[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SystemControlBackgroundAltHighBrush");
        var window = new Window { Content = new StackPanel { Children = { border, chrome, inherited } } };
        window.Show();

        try
        {
            app.RequestedThemeVariant = spike;
            Out?.WriteLine($"SPIKE custom: token={Describe(border.Background)} chrome={Describe(chrome.Background)} inheritedFromDark={Describe(inherited.Background)} actual={window.ActualThemeVariant}");
            ((ISolidColorBrush)border.Background!).Color.Should().Be(Color.Parse("#FF2E3440"));
            ((ISolidColorBrush)chrome.Background!).Color.Should().Be(Color.Parse("#FF3B4252"));
            inherited.Background.Should().NotBeNull("Fluent's Dark value should be inherited by the custom variant");

            app.RequestedThemeVariant = ThemeVariant.Light;
            Out?.WriteLine($"SPIKE after switch to Light: token={Describe(border.Background)} chrome={Describe(chrome.Background)} inherited={Describe(inherited.Background)}");
            border.Background.Should().BeNull("a custom-only token is missing in Light unless the format supplies a fallback");
            ((ISolidColorBrush)chrome.Background!).Color.Should().NotBe(Color.Parse("#FF3B4252"));

            // And back again, without restarting.
            app.RequestedThemeVariant = spike;
            ((ISolidColorBrush)chrome.Background!).Color.Should().Be(Color.Parse("#FF3B4252"));
        }
        finally
        {
            window.Close();
            app.RequestedThemeVariant = ThemeVariant.Default;
            app.Resources.ThemeDictionaries.Remove(spike);
        }
    }

    [AvaloniaFact]
    public void Outline_icon_from_svg_path_data_strokes_with_a_theme_brush()
    {
        // Lucide "folder" (ISC). Lucide icons are stroke-only (fill none, stroke-width 2, 24x24).
        var geometry = StreamGeometry.Parse("M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z");
        var path = new Avalonia.Controls.Shapes.Path
        {
            Data = geometry, Stroke = Brushes.White, StrokeThickness = 2,
            StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round,
        };
        var viewbox = new Viewbox { Width = 20, Height = 20, Child = new Canvas { Width = 24, Height = 24, Children = { path } } };
        var window = new Window { Content = viewbox };
        window.Show();
        Out?.WriteLine($"SPIKE icon bounds={geometry.Bounds} pathIconExists={typeof(PathIcon).FullName}");
        geometry.Bounds.Width.Should().BeGreaterThan(0);
        window.Close();
    }

    [AvaloniaFact]
    public void Runtime_xaml_loader_is_not_shipped()
    {
        var loader = Type.GetType("Avalonia.Markup.Xaml.AvaloniaRuntimeXamlLoader, Avalonia.Markup.Xaml.Loader");
        var loaded = AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name!.StartsWith("Avalonia.Markup", StringComparison.Ordinal)).Select(a => a.GetName().Name);
        Out?.WriteLine($"SPIKE runtime loader type={(loader is null ? "absent" : loader.AssemblyQualifiedName)} markupAssemblies={string.Join(",", loaded)}");
    }

    private static string Describe(object? o) => o switch
    {
        null => "MISSING",
        ISolidColorBrush b => $"brush {b.Color}",
        Color c => $"color {c}",
        _ => $"{o.GetType().Name} {o}",
    };
}
