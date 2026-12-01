using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using AwesomeAssertions;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The <c>PolyTerm.*</c> colour tokens (issue #448): defined for both Dark and Light, every token the app
/// uses exists, and no colours are hardcoded outside Themes/Tokens.axaml.
/// </summary>
public sealed partial class ThemeTokensTests
{
    private static ResourceDictionary LoadTokens() =>
        (ResourceDictionary)AvaloniaXamlLoader.Load(new Uri("avares://PolyTerm/Themes/Tokens.axaml"));

    private static IReadOnlyList<string> TokenKeys(ResourceDictionary tokens, ThemeVariant variant) =>
        ((ResourceDictionary)tokens.ThemeDictionaries[variant]).Keys.Cast<string>().Order(StringComparer.Ordinal).ToList();

    [AvaloniaFact]
    public void DarkAndLight_DefineTheSameTokens_AllBrushes()
    {
        var tokens = LoadTokens();

        var dark = TokenKeys(tokens, ThemeVariant.Dark);
        var light = TokenKeys(tokens, ThemeVariant.Light);

        dark.Should().NotBeEmpty();
        light.Should().Equal(dark, "a token missing from one variant resolves to nothing there");
        dark.Should().OnlyContain(k => k.StartsWith("PolyTerm.", StringComparison.Ordinal));
        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            foreach (var key in dark)
            {
                tokens.TryGetResource(key, variant, out var value).Should().BeTrue();
                value.Should().BeAssignableTo<ISolidColorBrush>($"{key} ({variant})");
            }
    }

    [AvaloniaFact]
    public void EveryTabColour_HasAToken()
    {
        var dark = TokenKeys(LoadTokens(), ThemeVariant.Dark);

        dark.Should().Contain(TabColors.All.Select(TabColors.ResourceKey).Cast<string>());
    }

    [AvaloniaFact]
    public void EveryTokenTheAppUses_IsDefined()
    {
        var used = AppSources("*.axaml")
            .SelectMany(f => DynamicResourceToken().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Concat(AppSources("*.cs").SelectMany(f => TokenLiteral().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value)))
            .Distinct()
            .ToList();

        used.Should().Contain("PolyTerm.Status.Danger.Text", "the scan has to find the tokens the views use");
        TokenKeys(LoadTokens(), ThemeVariant.Dark).Should().Contain(used);
    }

    [Fact]
    public void NoColoursAreHardcoded_OutsideTheTokens()
    {
        var offenders = AppSources("*.axaml")
            .Where(f => Path.GetFileName(f) != "Tokens.axaml")
            .SelectMany(f => HardcodedXamlColour().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}"))
            .Concat(AppSources("*.cs")
                .SelectMany(f => HardcodedCodeColour().Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Value}")))
            .ToList();

        offenders.Should().BeEmpty("UI colours come from the PolyTerm.* tokens in Themes/Tokens.axaml");
    }

    [AvaloniaFact]
    public void ForegroundKey_FollowsTheTokenAndClearsWhenNull()
    {
        var window = new Window { RequestedThemeVariant = ThemeVariant.Dark };
        window.Resources.MergedDictionaries.Add(LoadTokens());
        var text = new TextBlock();
        window.Content = text;
        window.Show();

        ThemeResource.SetForegroundKey(text, "PolyTerm.TabColor.Red");
        ((ISolidColorBrush)text.Foreground!).Color.Should().Be(Color.Parse("#E5484D"));

        ThemeResource.SetForegroundKey(text, "PolyTerm.TabColor.Blue");
        ((ISolidColorBrush)text.Foreground!).Color.Should().Be(Color.Parse("#3E8EED"));

        ThemeResource.SetForegroundKey(text, null);
        text.IsSet(TextBlock.ForegroundProperty).Should().BeFalse("no key goes back to the inherited colour");
        window.Close();
    }

    /// <summary>The app's source files (src/PolyTerm.App), found from this file's own path at build time.</summary>
    private static IEnumerable<string> AppSources(string pattern, [CallerFilePath] string thisFile = "")
    {
        var appDir = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "PolyTerm.App"));
        Directory.Exists(appDir).Should().BeTrue($"the app's sources should be at {appDir}");
        var sep = Path.DirectorySeparatorChar;
        return Directory.EnumerateFiles(appDir, pattern, SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"));
    }

    [GeneratedRegex(@"\{DynamicResource\s+(PolyTerm\.[\w.]+)\}")]
    private static partial Regex DynamicResourceToken();

    /// <summary>A complete token name in a C# string, such as <c>"PolyTerm.Status.Danger.Text"</c>.</summary>
    [GeneratedRegex(@"""(PolyTerm\.(?!App\.)[A-Z]\w*(?:\.[A-Z]\w*)+)""")]
    private static partial Regex TokenLiteral();

    /// <summary>A brush or colour attribute set to anything but a markup extension or Transparent.</summary>
    [GeneratedRegex(@"\b(?:Foreground|Background|Fill|Stroke|BorderBrush|LineBrush|Color)=""(?!\{|Transparent"")[^""]+""")]
    private static partial Regex HardcodedXamlColour();

    [GeneratedRegex(@"\bColor\.(?:Parse|FromRgb|FromArgb|FromUInt32)\(|\bColors\.(?!Transparent\b)\w+|\bBrushes\.(?!Transparent\b)\w+")]
    private static partial Regex HardcodedCodeColour();
}
