using Avalonia.Headless.XUnit;
using Avalonia.Media;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using Xunit;

using static PolyTerm.App.Tests.ThemeTestHost;

namespace PolyTerm.App.Tests;

/// <summary>
/// <see cref="ThemeLoader"/> (issue #452): theme files are treated as untrusted. Nothing in one may take the
/// app down, an unusable file is rejected, and a bad or unreadable entry is dropped with a log line.
/// </summary>
public sealed class ThemeLoaderTests
{
    private readonly ListLogger _log = new();

    private static Color Hex(uint argb) =>
        new((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    [AvaloniaFact]
    public void ReadsBothVariants_TheirColoursAndSuggestedScheme()
    {
        var theme = Load(Theme(
            dark: """ "colors": { "Fluent.Accent": "#88C0D0", "PolyTerm.Recording.Paused": "#80EBCB8B" }, "suggestedTerminalScheme": "Nord" """,
            light: ""), _log)!;

        theme.Id.Should().Be("mine");
        theme.HasBothVariants.Should().BeTrue();
        theme.Icons.Should().BeSameAs(IconLibrary.BuiltIn["classic"]);
        theme.Dark!.Overrides["Fluent.Accent"].Should().Be(Hex(0xFF88C0D0));
        theme.Dark.Overrides["PolyTerm.Recording.Paused"].Should().Be(Hex(0x80EBCB8B));
        theme.Dark.SuggestedTerminalScheme.Should().Be("Nord");
        theme.Light!.ChangesColours.Should().BeFalse();
        _log.Entries.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{ "formatVersion": 1, "id": "x" """)]
    [InlineData("""{ "id": "x", "variants": { "dark": {} } }""")]
    [InlineData("""{ "formatVersion": 2, "id": "x", "variants": { "dark": {} } }""")]
    [InlineData("""{ "formatVersion": "1", "id": "x", "variants": { "dark": {} } }""")]
    [InlineData("""{ "formatVersion": 1, "variants": { "dark": {} } }""")]
    [InlineData("""{ "formatVersion": 1, "id": 7, "variants": { "dark": {} } }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x" }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x", "variants": [] }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x", "variants": {} }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x", "variants": { "sepia": {} } }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x", "variants": { "dark": 3 } }""")]
    [InlineData("""{ "formatVersion": 1, "id": "x", "variants": { "dark": { "colors": { "a": { "b": { "c": { "d": { "e": { "f": {} } } } } } } } } }""")]
    public void RejectsAFileItCantUse_WithAWarning(string json)
    {
        Load(json, _log).Should().BeNull();

        _log.Warnings.Should().Contain(m => m.Contains("was rejected", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void RejectsAFileThatIsTooLarge()
    {
        var json = Theme(dark: "") + new string(' ', ThemeLoader.MaxFileBytes);

        Load(json, _log).Should().BeNull();

        _log.Warnings.Should().ContainSingle().Which.Should().Contain("larger than");
    }

    [AvaloniaFact]
    public void RejectsTooManyEntries()
    {
        var colors = string.Join(", ", Enumerable.Range(0, ThemeLoader.MaxColors + 1).Select(i => $"\"x{i}\": \"#000000\""));

        Load(Theme(dark: $"\"colors\": {{ {colors} }}"), _log).Should().BeNull();
    }

    [AvaloniaFact]
    public void AStreamThatFailsIsARejection_NotACrash()
    {
        var stream = new MemoryStream();
        stream.Dispose();

        ThemeLoader.Load(stream, "test", () => null, IconLibrary.BuiltIn, Base(), _log).Should().BeNull();
    }

    [AvaloniaFact]
    public void IgnoresUnknownSections_WithALogLine()
    {
        var theme = Load("""
            { "formatVersion": 1, "id": "x", "sounds": { "bell": "ding" },
              "variants": { "dark": { "spacing": 4 }, "highContrast": {} } }
            """, _log);

        theme.Should().NotBeNull();
        theme!.Name.Should().Be("x", "the ID stands in for a missing name");
        _log.Entries.Should().HaveCount(3).And.OnlyContain(e => e.Level == LogLevel.Information);
        _log.Messages.Should().Contain(m => m.Contains("\"sounds\"", StringComparison.Ordinal))
            .And.Contain(m => m.Contains("\"variants.dark.spacing\"", StringComparison.Ordinal))
            .And.Contain(m => m.Contains("\"variants.highContrast\"", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void DropsUnknownTokensAndBadColours_AndKeepsTheRest()
    {
        var theme = Load(Theme(dark: """
            "colors": {
              "PolyTerm.Recording.Paused": "#EBCB8B",
              "PolyTerm.No.Such.Token": "#FFFFFF",
              "SystemControlForegroundBaseHighBrush": "#FFFFFF",
              "PolyTerm.IconColor.tree.folder": "#FFFFFF",
              "PolyTerm.Recording.Active": "red",
              "PolyTerm.Status.Success.Indicator": "#12345",
              "PolyTerm.Text.Disabled": "#GGGGGG",
              "PolyTerm.Toolbar.Checked.Border": 5
            }
            """), _log)!;

        theme.Dark!.Overrides.Keys.Should().Equal("PolyTerm.Recording.Paused");
        _log.Warnings.Should().HaveCount(7);
    }

    [AvaloniaFact]
    public void ASuggestedSchemeThatIsntABuiltInOne_IsKept_AndOnlyMentionedAtDebug()
    {
        // It may be installed, or be installed later (issue #674), so the loader doesn't drop it or warn. Nor does an
        // import list it as a problem (issue #676).
        var theme = Load(Theme(dark: """ "suggestedTerminalScheme": "Prism Dark" """, light: """ "suggestedTerminalScheme": "dracula" """), _log)!;

        theme.Dark!.SuggestedTerminalScheme.Should().Be("Prism Dark");
        theme.Light!.SuggestedTerminalScheme.Should().Be("dracula", "scheme names match without regard to case");
        _log.Warnings.Should().BeEmpty();
        _log.Entries.Should().ContainSingle().Which.Should().Match<(LogLevel Level, string Message)>(
            e => e.Level == LogLevel.Debug && e.Message.Contains("Prism Dark"));
    }

    [AvaloniaTheory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("4")]
    [InlineData("null")]
    public void ASuggestedSchemeThatIsntAShortString_IsDroppedWithAWarning(string value)
    {
        var theme = Load(Theme(dark: $$""" "suggestedTerminalScheme": {{value}} """), _log)!;

        theme.Dark!.SuggestedTerminalScheme.Should().BeNull();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("suggestedTerminalScheme");
    }

    [AvaloniaFact]
    public void ASuggestedSchemeThatIsTooLong_IsDroppedWithAWarning()
    {
        var theme = Load(Theme(dark: $$""" "suggestedTerminalScheme": "{{new string('x', 500)}}" """), _log)!;

        theme.Dark!.SuggestedTerminalScheme.Should().BeNull();
        _log.Warnings.Should().ContainSingle();
    }

    [AvaloniaFact]
    public void ASectionOfTheWrongKindIsIgnored()
    {
        var theme = Load(Theme(dark: """ "colors": [], "iconColors": "red", "suggestedTerminalScheme": 4 """), _log)!;

        theme.Dark!.ChangesColours.Should().BeFalse();
        theme.Dark.SuggestedTerminalScheme.Should().BeNull();
        _log.Warnings.Should().HaveCount(3);
    }

    [AvaloniaFact]
    public void DropsBadIconColours_UnknownIdsAndInvalidColours()
    {
        var theme = Load(Theme(dark: """
            "iconColors": {
              "action.connection.quick": "#E5A50A",
              "protocol.ssh": "#4CAF50",
              "protocol.nonsense": "#FFFFFF",
              "action.shell.new": "green",
              "tree.folder": null
            }
            """), _log)!;

        theme.Dark!.IconColors.Keys.Should().BeEquivalentTo("action.connection.quick", "protocol.ssh");
        _log.Warnings.Should().HaveCount(3);
    }

    [AvaloniaFact]
    public void DropsAnIconColourBelow3To1_PerVariant()
    {
        // The amber of the example on #452: clear on Dark, too pale on white.
        const string amber = """ "iconColors": { "action.connection.quick": "#E5A50A" } """;

        var theme = Load(Theme(dark: amber, light: amber), _log)!;

        theme.Dark!.IconColors.Should().ContainKey("action.connection.quick");
        theme.Light!.IconColors.Should().BeEmpty();
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("light").And.Contain("action.connection.quick");
    }

    [AvaloniaFact]
    public void AnIconColourHasToShowOnTheToolbarAsWellAsTheWindow()
    {
        // Mid grey shows on a black window, not on a toolbar of nearly the same grey.
        var theme = Load(Theme(dark: """
            "colors": { "Fluent.ChromeBackground": "#565656" },
            "iconColors": { "tree.folder": "#808080" }
            """), _log)!;

        theme.Dark!.Overrides.Should().ContainKey("Fluent.ChromeBackground");
        theme.Dark.IconColors.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void LowContrastText_GoesBackToTheBaseColour()
    {
        var theme = Load(Theme(dark: """
            "colors": {
              "PolyTerm.Status.Danger.Text": "#401010",
              "PolyTerm.Status.Danger.Background": "#22FF0000",
              "PolyTerm.Broadcast.Label": "#FFA500"
            }
            """), _log)!;

        theme.Dark!.Overrides.Keys.Should().BeEquivalentTo("PolyTerm.Status.Danger.Background", "PolyTerm.Broadcast.Label");
        _log.Warnings.Should().ContainSingle().Which.Should().Contain("PolyTerm.Status.Danger.Text").And.Contain("below 4.5:1");
    }

    [AvaloniaFact]
    public void ABackgroundTheBaseTextCantBeReadOn_GoesToo()
    {
        var theme = Load(Theme(dark: """
            "colors": { "PolyTerm.Broadcast.Background": "#FFFFAA", "PolyTerm.Broadcast.Label": "#FFFFFF" }
            """), _log)!;

        theme.Dark!.Overrides.Should().BeEmpty();
        _log.Warnings.Should().HaveCount(2);
    }

    [AvaloniaTheory]
    [InlineData("Fluent.WindowBackground")]
    [InlineData("Fluent.PanelBackground")]
    [InlineData("Fluent.ChromeBackground")]
    public void ASurfaceTheNormalTextCantBeReadOn_IsDropped(string name)
    {
        var colors = $"\"colors\": {{ \"{name}\": \"#F4F4F4\" }}";

        var theme = Load(Theme(dark: colors, light: colors), _log)!;

        theme.Dark!.Overrides.Should().BeEmpty("white text can't be read on it");
        theme.Light!.Overrides.Should().ContainKey(name);
    }

    [AvaloniaFact]
    public void IconsCanBeTheThemesOwn()
    {
        var theme = Load(Theme(dark: """ "iconColors": { "mine.extra": "#FFFFFF" } """, icons: "./icons.json"), _log,
            ownIcons: """
                { "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "glyph": "F" }, "mine.extra": { "glyph": "E" } } }
                """)!;

        theme.Icons!.Id.Should().Be("own");
        theme.Dark!.IconColors.Should().ContainKey("mine.extra", "an ID the theme's own set has is a known one");
        _log.Entries.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("./icons.json", null)]
    [InlineData("./icons.json", "broken")]
    [InlineData("../../icons.json", """{ "formatVersion": 1, "id": "own", "icons": {} }""")]
    [InlineData("no-such-set", null)]
    public void IconsThatCantBeUsed_CostTheThemeItsIcons_NotItself(string icons, string? ownIcons)
    {
        var theme = Load(Theme(dark: "", icons: icons), _log, ownIcons);

        theme.Should().NotBeNull();
        theme!.Icons.Should().BeNull("null means the default set");
        _log.Warnings.Should().Contain(m => m.Contains("gets the default set", StringComparison.Ordinal));
    }

    [AvaloniaFact]
    public void OpeningTheOwnIconsMayFail()
    {
        var theme = ThemeLoader.Load(Json(Theme(dark: "", icons: "./icons.json")), "test",
            () => throw new IOException("gone"), IconLibrary.BuiltIn, Base(), _log);

        theme.Should().NotBeNull();
        _log.Warnings.Should().Contain(m => m.Contains("gone", StringComparison.Ordinal));
    }
}
