using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// The themes that ship with the app (issue #452): only the default since issue #526. The checks for themes
/// with colours of their own are in <see cref="TestThemesTests"/>.
/// </summary>
public sealed class BuiltInThemesTests
{
    private static IReadOnlyList<ThemeDefinition> LoadAll(ListLogger log) => BuiltInThemes.Load(ThemeTestHost.Base(), log);

    [AvaloniaFact]
    public void AllLoad_WithNothingRejectedOrDropped()
    {
        var log = new ListLogger();

        var themes = LoadAll(log);

        log.Entries.Should().BeEmpty("a built-in theme passes every check as it stands");
        themes.Select(t => t.Id).Should().Equal("polyterm");
        themes.Select(t => t.Name).Should().Equal("PolyTerm");
    }

    [Fact]
    public void EveryThemeFolder_IsListed()
    {
        var folders = Directory.GetDirectories(ThemesFolder()).Select(Path.GetFileName);

        folders.Should().BeEquivalentTo(BuiltInThemes.Ids, "a folder that isn't listed would never be loaded");
    }

    [AvaloniaFact]
    public void TheDefault_ChangesNothingUsersSee()
    {
        // Today's Dark and Light with the emoji icons. Changing this takes a decision.
        var theme = LoadAll(new ListLogger()).Single(t => t.Id == BuiltInThemes.DefaultId);

        theme.HasBothVariants.Should().BeTrue();
        theme.Dark!.ChangesColours.Should().BeFalse();
        theme.Light!.ChangesColours.Should().BeFalse();
        theme.Icons.Should().BeSameAs(IconLibrary.BuiltIn["classic"]);
    }

    private static string ThemesFolder([CallerFilePath] string thisFile = "") => Path.GetFullPath(
        Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "src", "PolyTerm.App", "Assets", "Themes"));
}
