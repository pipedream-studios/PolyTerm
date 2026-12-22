using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers <see cref="TerminalAppearanceWindow"/> populating from <see cref="App.Settings"/>. Like
/// <see cref="VaultSettingsWindowTests"/>, never clicks Save - <c>App.SetTerminalAppearance</c> writes the real
/// per-user settings.json - so this mutates the in-memory settings only and restores them afterwards.
/// <para>
/// Also replaces the window's installed-font scan with one that finds nothing (issue #221). The real scan
/// measures fonts on a thread-pool thread after the test has finished and disposed its headless app's fonts,
/// which crashed the run with an uncatchable ObjectDisposedException inside HarfBuzz.
/// </para>
/// </summary>
[Collection("AppSettings")]
public sealed class TerminalAppearanceWindowTests : IDisposable
{
    private readonly string? _originalFamily = App.Settings.TerminalFontFamily;
    private readonly double _originalSize = App.Settings.TerminalFontSize;
    private readonly string? _originalScheme = App.Settings.TerminalColorScheme;
    private readonly string _originalCursor = App.Settings.TerminalCursorStyle;
    private readonly Func<IReadOnlyList<string>> _originalScan = TerminalAppearanceWindow.ScanInstalledMonospace;

    public TerminalAppearanceWindowTests() => TerminalAppearanceWindow.ScanInstalledMonospace = () => [];

    public void Dispose()
    {
        TerminalAppearanceWindow.ScanInstalledMonospace = _originalScan;
        App.Settings.TerminalFontFamily = _originalFamily;
        App.Settings.TerminalFontSize = _originalSize;
        App.Settings.TerminalColorScheme = _originalScheme;
        App.Settings.TerminalCursorStyle = _originalCursor;
    }

    private static TerminalAppearanceWindow.FontChoice Selected(TerminalAppearanceWindow w) =>
        (TerminalAppearanceWindow.FontChoice)w.FindControl<ComboBox>("FontCombo")!.SelectedItem!;

    [AvaloniaFact]
    public void NoSavedFamily_SelectsTheDefaultForThisOS_AndListsEveryBundledFont()
    {
        App.Settings.TerminalFontFamily = null;
        App.Settings.TerminalFontSize = 15;

        var window = new TerminalAppearanceWindow();
        var combo = window.FindControl<ComboBox>("FontCombo")!;

        Selected(window).Family.Should().BeNull();
        Selected(window).Label.Should().Contain(TerminalFonts.PlatformDefault);
        combo.Items.Cast<TerminalAppearanceWindow.FontChoice>().Select(c => c.Family)
            .Should().ContainInOrder(TerminalFonts.Bundled);
        window.FindControl<NumericUpDown>("SizeBox")!.Value.Should().Be(15);
    }

    [AvaloniaFact]
    public void SavedBundledFamily_IsSelected()
    {
        App.Settings.TerminalFontFamily = "Hack";

        Selected(new TerminalAppearanceWindow()).Family.Should().Be("Hack");
    }

    [AvaloniaFact]
    public void SavedInstalledFamily_IsSelectable_BeforeTheInstalledScanFinishes()
    {
        App.Settings.TerminalFontFamily = "Some Installed Mono";

        Selected(new TerminalAppearanceWindow()).Family.Should().Be("Some Installed Mono");
    }

    [AvaloniaFact]
    public void NoSavedScheme_SelectsMatchTheme_AndListsEveryBuiltInAfterIt()
    {
        App.Settings.TerminalColorScheme = null;

        var window = new TerminalAppearanceWindow();

        window.SelectedScheme.Should().Be(TerminalAppearanceWindow.MatchTheme);
        window.SchemeToSave.Should().BeNull();
        window.FindControl<ComboBox>("SchemeCombo")!.Items.Cast<string>()
            .Should().Equal(new[] { window.MatchThemeLabel }.Concat(TerminalColorScheme.BuiltIn.Select(s => s.Name)));
        window.MatchThemeLabel.Should().Be("Match theme (PolyTerm Dark)", "with no theme suggestion, the default is what Match theme gives");
    }

    [AvaloniaFact]
    public void ASavedSchemeThatIsntInstalled_StaysChosen_AndIsSavedAgainAsItWas()
    {
        App.Settings.TerminalColorScheme = "Not A Scheme";

        var window = new TerminalAppearanceWindow();

        window.FindControl<ComboBox>("SchemeCombo")!.SelectedItem.Should().Be("Not A Scheme (not installed)");
        window.SelectedScheme.Should().Be("Not A Scheme");
        window.SchemeToSave.Should().Be("Not A Scheme");
    }

    [AvaloniaFact]
    public void InstalledSchemes_AreListedAfterTheBuiltInOnes()
    {
        var original = App.TerminalSchemes;
        try
        {
            App.TerminalSchemes = new TerminalSchemes([TerminalSchemeTests.Scheme("Prism Dark")]);
            App.Settings.TerminalColorScheme = "prism dark";

            var window = new TerminalAppearanceWindow();

            window.FindControl<ComboBox>("SchemeCombo")!.Items.Cast<string>().Should().Equal(
                [window.MatchThemeLabel, .. TerminalColorScheme.BuiltIn.Select(s => s.Name), "Prism Dark"]);
            window.SelectedScheme.Should().Be("Prism Dark");
        }
        finally
        {
            App.TerminalSchemes = original;
        }
    }

    [AvaloniaFact]
    public void TheDefaultScheme_IsSavedByName_SoItCanBeChosenOverATheme()
    {
        App.Settings.TerminalColorScheme = null;
        var window = new TerminalAppearanceWindow();

        window.FindControl<ComboBox>("SchemeCombo")!.SelectedItem = TerminalColorScheme.DefaultName;

        window.SchemeToSave.Should().Be(TerminalColorScheme.DefaultName);
    }

    [AvaloniaFact]
    public void SavedSchemeAndCursor_AreSelected()
    {
        App.Settings.TerminalColorScheme = "dracula";
        App.Settings.TerminalCursorStyle = "Block";

        var window = new TerminalAppearanceWindow();

        window.SelectedScheme.Should().Be("Dracula", "the scheme's canonical name, matched case-insensitively");
        window.SelectedCursor.Should().Be("Block");
    }

    [AvaloniaFact]
    public void UnknownSavedCursor_FallsBackToUnderline()
    {
        App.Settings.TerminalCursorStyle = "Squiggle";

        new TerminalAppearanceWindow().SelectedCursor.Should().Be("Underline");
    }
}
