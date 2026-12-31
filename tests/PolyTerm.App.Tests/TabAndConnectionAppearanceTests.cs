using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Covers tab customisation (rename, tab colour, the header's right-click menu) and the per-connection
/// appearance settings ("colorScheme" and "tabColor" in the profile, edited on the connection's Organization tab).
/// </summary>
public sealed class TabAndConnectionAppearanceTests
{
    private static ConnectionProfile Profile(params (string Key, string Value)[] settings) => new()
    {
        Name = "prod", ProtocolId = "ssh",
        Settings = settings.ToDictionary(s => s.Key, s => JsonSerializer.SerializeToElement(s.Value)),
    };

    private static SessionTabViewModel Tab(ConnectionProfile? profile = null) =>
        new(new FakeSession { Profile = profile ?? Profile(), Terminal = new FakeTerminalChannel() });

    private static TabGroups NoGroups() => new([], () => null);

    // ─── Tab title / colour ────────────────────────────────────────────────

    [AvaloniaFact]
    public void CustomTitle_OverridesTheAutomaticTitle_AndClearingItRestoresIt()
    {
        var tab = Tab();
        tab.OscTitle = "rob@prod: ~";

        tab.CustomTitle = "Prod DB";
        tab.Title.Should().Be("Prod DB", "a name the user gave the tab beats the OSC title the shell sends");

        tab.CustomTitle = null;
        tab.Title.Should().Be("rob@prod: ~");
    }

    [AvaloniaFact]
    public void TabColor_StartsFromTheConnectionsSetting()
    {
        var tab = Tab(Profile(("tabColor", "red")));

        tab.TabColor.Should().Be("Red", "normalised to the palette's own spelling");
        tab.HasTabColor.Should().BeTrue();
        tab.TabColorKey.Should().Be("PolyTerm.TabColor.Red");
    }

    [AvaloniaFact]
    public void SetTabColor_WithAnUnknownName_ResetsToTheThemeDefault()
    {
        var tab = Tab(Profile(("tabColor", "Blue")));

        tab.SetTabColorCommand.Execute("Chartreuse");

        tab.TabColor.Should().BeNull();
        tab.HasTabColor.Should().BeFalse();
        tab.TabColorKey.Should().BeNull();
    }

    [AvaloniaFact]
    public void TabHeaderMenu_ListsRenameColourAndClose_WithTheCurrentColourTicked()
    {
        var tab = Tab(Profile(("tabColor", "Green")));
        SessionTabViewModel? renamed = null;

        var menu = TabHeaderMenu.Build(tab, NoGroups(), t => renamed = t, _ => { }, _ => { });
        var items = menu.Items.OfType<MenuItem>().ToList();

        items.Where(i => i.IsVisible).Select(i => i.Header).Should().Equal("Rename…", "Tab Colour", "Add to Group", "Close");

        var colours = items[1].Items.OfType<MenuItem>().ToList();
        colours.Select(i => i.Header).Should().Equal(["Default", .. TabColors.All]);
        colours.Where(i => i.IsChecked).Select(i => i.Header).Should().Equal("Green");

        colours.Single(i => (string)i.Header! == "Purple").Command!.Execute("Purple");
        tab.TabColor.Should().Be("Purple");

        items[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        renamed.Should().BeSameAs(tab);
    }

    [AvaloniaFact]
    public void TabHeaderMenu_OffersCopyError_OnlyWhileTheTabHasOne()
    {
        var tab = Tab(Profile());
        SessionTabViewModel? copied = null;
        var menu = TabHeaderMenu.Build(tab, NoGroups(), _ => { }, _ => { }, t => copied = t);
        var copyError = menu.Items.OfType<MenuItem>().Single(i => (string)i.Header! == "Copy Error");
        var header = new Avalonia.Controls.Border { ContextMenu = menu };
        var window = new Avalonia.Controls.Window { Content = header };
        window.Show();

        // The menu already exists by the time the error arrives, as it does on a real tab.
        // Cancelled once Build's own handler has run: this themeless test app has nothing to show a popup in.
        var openings = 0;
        menu.Opening += (_, e) => { openings++; e.Cancel = true; };
        void Reopen() => header.RaiseEvent(new Avalonia.Input.ContextRequestedEventArgs());

        copyError.IsVisible.Should().BeFalse();

        tab.LastErrorMessage = "RDP fatal error 3.";
        Reopen();
        copyError.IsVisible.Should().BeTrue();
        copyError.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        copied.Should().BeSameAs(tab);

        tab.LastErrorMessage = null;
        Reopen();
        copyError.IsVisible.Should().BeFalse();
        openings.Should().Be(2);

        window.Close();
    }

    // ─── Per-connection colour scheme ─────────────────────────────────────

    [Fact]
    public void ResolveColorScheme_ConnectionOverrideWins_OverTheAppWideScheme()
    {
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(("colorScheme", "Solarized Light")), "Dracula")
            .Name.Should().Be("Solarized Light");
    }

    [Fact]
    public void ResolveColorScheme_NoOverride_UsesTheAppWideScheme()
    {
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(), "Dracula").Name.Should().Be("Dracula");
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(("colorScheme", "")), "Nord").Name.Should().Be("Nord");
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, null).Name.Should().Be(TerminalColorScheme.DefaultName);
    }

    [Fact]
    public void ResolveColorScheme_AChosenSchemeThatIsntInstalled_ShowsTheDefault()
    {
        // As an uninstalled theme does (issue #673): the saved name stays, and is used once the scheme is installed.
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(("colorScheme", "Not A Scheme")), "Nord", "Dracula")
            .Name.Should().Be(TerminalColorScheme.DefaultName);
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, "Not A Scheme", "Nord").Name.Should().Be(TerminalColorScheme.DefaultName);
    }

    [Fact]
    public void ResolveColorScheme_FindsInstalledSchemes()
    {
        var installed = TerminalSchemeTests.Scheme("Prism Dark");
        var schemes = new TerminalSchemes([installed]);

        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(("colorScheme", "prism dark")), "Nord", null, schemes)
            .Should().BeSameAs(installed);
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, "Prism Dark", null, schemes).Should().BeSameAs(installed);
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, null, "Prism Dark", schemes).Should().BeSameAs(installed);
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, "Prism Dark", null, TerminalSchemes.BuiltInOnly)
            .Name.Should().Be(TerminalColorScheme.DefaultName, "once it is removed");
    }

    [AvaloniaFact]
    public void OpenTerminals_SwitchWhenTheirSchemeIsInstalledOrRemoved_KeepingTheirOwnZoom()
    {
        var originalSchemes = App.TerminalSchemes;
        var originalChoice = App.Settings.TerminalColorScheme;
        try
        {
            App.TerminalSchemes = TerminalSchemes.BuiltInOnly;
            App.Settings.TerminalColorScheme = "Prism Dark";
            var surface = (TerminalSurface)new SessionSurfaceTemplateSelector().Build(null);
            var window = new Window { Content = surface };
            window.Show();
            surface.ColorScheme.Name.Should().Be(TerminalColorScheme.DefaultName, "the chosen scheme isn't installed yet");
            surface.FontSize = 23; // as Ctrl+wheel does

            var installed = TerminalSchemeTests.Scheme("Prism Dark");
            App.SetTerminalSchemes(new TerminalSchemes([installed]));
            surface.ColorScheme.Should().BeSameAs(installed);
            surface.FontSize.Should().Be(23, "installing a scheme doesn't apply the saved font size again");

            App.SetTerminalSchemes(TerminalSchemes.BuiltInOnly);
            surface.ColorScheme.Name.Should().Be(TerminalColorScheme.DefaultName);
            window.Close();
        }
        finally
        {
            App.TerminalSchemes = originalSchemes;
            App.Settings.TerminalColorScheme = originalChoice;
        }
    }

    [Fact]
    public void ResolveColorScheme_WithNoSchemeChosen_TakesTheThemesSuggestion()
    {
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, null, "Nord").Name.Should().Be("Nord");
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(), null, "Nord").Name.Should().Be("Nord");
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, null, "Not A Scheme").Name.Should().Be(TerminalColorScheme.DefaultName);
    }

    [Fact]
    public void ResolveColorScheme_AChosenScheme_IsNeverChangedByATheme()
    {
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, "Dracula", "Nord").Name.Should().Be("Dracula");
        SessionSurfaceTemplateSelector.ResolveColorScheme(null, TerminalColorScheme.DefaultName, "Nord").Name
            .Should().Be(TerminalColorScheme.DefaultName, "the default scheme chosen by name still wins");
        SessionSurfaceTemplateSelector.ResolveColorScheme(Profile(("colorScheme", "Solarized Light")), "Dracula", "Nord")
            .Name.Should().Be("Solarized Light");
    }

    // ─── Connection editor ────────────────────────────────────────────────

    private static (NewConnectionViewModel Vm, Func<ConnectionProfile?> Saved) MakeEditor(ConnectionProfile? existing = null) =>
        ConnectionEditor.Open([ConnectionEditor.Protocol("ssh", "SSH", 22)], existing);

    [AvaloniaFact]
    public async Task Editor_SavesSchemeAndTabColour_AndOmitsThemWhenLeftAtInheritAndNone()
    {
        var (vm, saved) = MakeEditor();
        vm.Name = "prod";
        vm.Host = "prod.example.com";
        vm.SelectedColorScheme = "Gruvbox Dark";
        vm.SelectedTabColor = "Red";

        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["colorScheme"].GetString().Should().Be("Gruvbox Dark");
        saved()!.Settings["tabColor"].GetString().Should().Be("Red");

        vm.SelectedColorScheme = "Inherit";
        vm.SelectedTabColor = "None";
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings.Should().NotContainKey("colorScheme", "Inherit means no override, so nothing is stored");
        saved()!.Settings.Should().NotContainKey("tabColor");
    }

    [AvaloniaFact]
    public void Editor_LoadsAnExistingProfilesSchemeAndTabColour()
    {
        var (vm, _) = MakeEditor(Profile(("colorScheme", "nord"), ("tabColor", "teal")));

        vm.SelectedColorScheme.Should().Be("Nord");
        vm.SelectedTabColor.Should().Be("Teal");
    }

    [AvaloniaFact]
    public void Editor_ListsInstalledSchemesAfterTheBuiltInOnes()
    {
        var original = App.TerminalSchemes;
        try
        {
            App.TerminalSchemes = new TerminalSchemes([TerminalSchemeTests.Scheme("Prism Dark")]);
            var (vm, _) = MakeEditor(Profile(("colorScheme", "prism dark")));

            vm.ColorSchemeOptions.Should().Equal([vm.InheritColorSchemeLabel, .. TerminalColorScheme.BuiltIn.Select(s => s.Name), "Prism Dark"]);
            vm.InheritColorSchemeLabel.Should().StartWith("Inherit (");
            vm.SelectedColorScheme.Should().Be("Prism Dark");
        }
        finally
        {
            App.TerminalSchemes = original;
        }
    }

    [AvaloniaFact]
    public async Task Editor_InheritSaysWhatItGives_AndStillSavesNothing()
    {
        var original = App.Settings.TerminalColorScheme;
        try
        {
            App.Settings.TerminalColorScheme = "Dracula";
            var (vm, saved) = MakeEditor();

            vm.InheritColorSchemeLabel.Should().Be("Inherit (Dracula)");
            vm.SelectedColorScheme.Should().Be("Inherit (Dracula)");

            vm.Name = "prod";
            vm.Host = "prod.example.com";
            await vm.SaveCommand.ExecuteAsync(null);
            saved()!.Settings.Should().NotContainKey("colorScheme");

            App.Settings.TerminalColorScheme = "Gone";
            MakeEditor().Vm.InheritColorSchemeLabel.Should().Be("Inherit (Gone, not installed: default used)");
        }
        finally
        {
            App.Settings.TerminalColorScheme = original;
        }
    }

    [AvaloniaFact]
    public async Task Editor_KeepsASavedSchemeThatIsntInstalled()
    {
        var (vm, saved) = MakeEditor(Profile(("colorScheme", "Prism Dark")));

        vm.ColorSchemeOptions[^1].Should().Be("Prism Dark (not installed)");
        vm.SelectedColorScheme.Should().Be("Prism Dark (not installed)");

        vm.Name = "prod";
        vm.Host = "prod.example.com";
        await vm.SaveCommand.ExecuteAsync(null);

        saved()!.Settings["colorScheme"].GetString().Should().Be("Prism Dark", "the name is saved again as it was");
    }
}
