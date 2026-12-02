using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The themes that ship with the app (issue #452).</summary>
public sealed class BuiltInThemesTests
{
    private static IReadOnlyList<ThemeDefinition> LoadAll(ListLogger log) => BuiltInThemes.Load(ThemeTestHost.Base(), log);

    private static ThemeDefinition Theme(string id) => LoadAll(new ListLogger()).Single(t => t.Id == id);

    [AvaloniaFact]
    public void AllLoad_WithNothingRejectedOrDropped()
    {
        var log = new ListLogger();

        var themes = LoadAll(log);

        log.Entries.Should().BeEmpty("a built-in theme passes every check as it stands");
        themes.Select(t => t.Id).Should().Equal("polyterm", "polyterm-outline", "nord", "solarized-light");
        themes.Select(t => t.Name).Should().Equal("PolyTerm", "PolyTerm Outline", "Nord", "Solarized Light");
    }

    [Fact]
    public void EveryThemeFolder_IsListed()
    {
        var folders = Directory.GetDirectories(ThemesFolder()).Select(Path.GetFileName);

        folders.Should().BeEquivalentTo(BuiltInThemes.Ids, "a folder that isn't listed would never be loaded");
    }

    [AvaloniaTheory]
    [InlineData("polyterm", "classic")]
    [InlineData("polyterm-outline", "lucide")]
    [InlineData("nord", "lucide")]
    [InlineData("solarized-light", "lucide")]
    public void EachHasItsIcons(string themeId, string iconSet) =>
        Theme(themeId).Icons.Should().BeSameAs(IconLibrary.BuiltIn[iconSet]);

    [AvaloniaFact]
    public void TheDefault_ChangesNothingUsersSee()
    {
        // Today's Dark and Light with the emoji icons. Changing this takes a decision.
        var theme = Theme(BuiltInThemes.DefaultId);

        theme.HasBothVariants.Should().BeTrue();
        theme.Dark!.ChangesColours.Should().BeFalse();
        theme.Light!.ChangesColours.Should().BeFalse();
        theme.Icons!.Id.Should().Be("classic");
    }

    [AvaloniaFact]
    public void Outline_IsPolyTermsColoursInBothVariants()
    {
        var theme = Theme("polyterm-outline");

        theme.HasBothVariants.Should().BeTrue();
        theme.Dark!.ChangesColours.Should().BeFalse();
        theme.Light!.ChangesColours.Should().BeFalse();
    }

    [AvaloniaFact]
    public void NordIsDarkOnly_AndSolarizedLightIsLightOnly()
    {
        Theme("nord").Light.Should().BeNull();
        Theme("nord").Dark.Should().NotBeNull();
        Theme("solarized-light").Dark.Should().BeNull();
        Theme("solarized-light").Light.Should().NotBeNull();
    }

    [AvaloniaFact]
    public void SuggestedTerminalSchemes_Exist()
    {
        var suggested = LoadAll(new ListLogger())
            .SelectMany(t => new[] { t.Dark?.SuggestedTerminalScheme, t.Light?.SuggestedTerminalScheme })
            .OfType<string>()
            .ToList();

        suggested.Should().NotBeEmpty();
        TerminalColorScheme.BuiltIn.Select(s => s.Name).Should().Contain(suggested);
    }

    /// <summary>
    /// The loader only checks what a theme sets. A theme with colours of its own also has to leave every text
    /// colour readable, including the ones it might have left to the base.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("nord", true)]
    [InlineData("solarized-light", false)]
    public void ThemesWithColoursOfTheirOwn_HaveReadableTextEverywhere(string themeId, bool dark)
    {
        var baseColors = ThemeTestHost.Base();
        var theme = Theme(themeId);
        var colors = (dark ? theme.Dark : theme.Light)!.Overrides;
        Color Get(string name) => colors.TryGetValue(name, out var own) ? own : baseColors.Get(name, dark)!.Value;

        var failures = new List<string>();
        foreach (var rule in TextRule.All)
        {
            foreach (var surfaceName in rule.Surfaces)
            {
                var surface = Get(surfaceName);
                if (rule.Background is { } background)
                    Check(rule.Text, ColorContrast.Over(Get(background), surface), $"{background} on {surfaceName}");
                if (rule.Background is null || rule.AlsoOnSurface)
                    Check(rule.Text, surface, surfaceName);
            }
        }
        foreach (var surfaceName in new[] { ThemeBase.WindowBackground, ThemeBase.PanelBackground, ThemeBase.ChromeBackground })
        {
            Check(null, Get(surfaceName), surfaceName);
        }
        Check("PolyTerm.Status.Danger.Text", ColorContrast.Over(Get("PolyTerm.Status.Danger.Background"), Get(ThemeBase.PanelBackground)), "SFTP banner");

        failures.Should().BeEmpty();

        void Check(string? textName, Color under, string where)
        {
            var text = textName is null ? baseColors.PrimaryText(dark) : Get(textName);
            var ratio = ColorContrast.Ratio(text, under);
            if (ratio < ColorContrast.Text)
                failures.Add(FormattableString.Invariant($"{textName ?? "normal text"} on {where}: {ratio:0.00}:1"));
        }
    }

    [AvaloniaTheory]
    [InlineData("nord", true)]
    [InlineData("solarized-light", false)]
    public void ThemesWithColoursOfTheirOwn_HaveVisibleRecordingColours(string themeId, bool dark)
    {
        var theme = Theme(themeId);
        var colors = (dark ? theme.Dark : theme.Light)!.Overrides;

        foreach (var token in new[] { "PolyTerm.Recording.Active", "PolyTerm.Recording.Paused" })
        foreach (var surface in new[] { ThemeBase.WindowBackground, ThemeBase.ChromeBackground })
            ColorContrast.Ratio(colors[token], colors[surface]).Should()
                .BeGreaterThanOrEqualTo(ColorContrast.Graphic, $"{token} on {surface}");
    }

    [AvaloniaFact]
    public void EveryToken_IsSetByThemesWithColoursOfTheirOwn()
    {
        // So that a theme can't end up half in PolyTerm's colours. A new token needs a value in each.
        var tokens = ((Avalonia.Controls.ResourceDictionary)((Avalonia.Controls.ResourceDictionary)
                Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(new Uri("avares://PolyTerm/Themes/Tokens.axaml")))
            .ThemeDictionaries[Avalonia.Styling.ThemeVariant.Dark]).Keys.Cast<string>().ToList();
        var expected = tokens.Concat(ThemeBase.FluentNames.Keys).ToList();

        Theme("nord").Dark!.Overrides.Keys.Should().BeEquivalentTo(expected);
        Theme("solarized-light").Light!.Overrides.Keys.Should().BeEquivalentTo(expected);
    }

    private static string ThemesFolder([CallerFilePath] string thisFile = "") => Path.GetFullPath(
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "PolyTerm.App", "Assets", "Themes"));
}
