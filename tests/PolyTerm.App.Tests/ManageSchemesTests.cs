using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Terminal schemes in Manage Themes (issue #676): scheme zips, installing, updating and removing schemes, a theme
/// bringing its schemes, and Terminal Appearance's Get more…. Nothing here uses the network.
/// </summary>
[Collection("AppSettings")]
public sealed class ManageSchemesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-schemes-ui-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;
    private readonly InstalledSchemes _schemes;
    private readonly FakeThemeRepository _repo = new();
    private readonly List<string> _asked = [];
    private readonly TerminalSchemes _originalSchemes = App.TerminalSchemes;
    private readonly Func<IReadOnlyList<string>> _originalScan = TerminalAppearanceWindow.ScanInstalledMonospace;
    private readonly string? _originalScheme = App.Settings.TerminalColorScheme;
    private bool _answer = true;

    public ManageSchemesTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(Path.Combine(_root, "themes"), baseColors, _logger);
        _schemes = new InstalledSchemes(Path.Combine(_root, "terminal-schemes"), _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
        TerminalAppearanceWindow.ScanInstalledMonospace = () => [];
    }

    public void Dispose()
    {
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        App.TerminalSchemes = _originalSchemes;
        App.Settings.TerminalColorScheme = _originalScheme;
        TerminalAppearanceWindow.ScanInstalledMonospace = _originalScan;
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static readonly string s_ansi = string.Join(", ", Enumerable.Range(0, 16).Select(i => $"\"#{i * 15:X2}2040\""));

    private static string Scheme(string id, string name, string background = "#1A1B26", string extra = "") => $$"""
        { "formatVersion": 1, "id": "{{id}}", "name": "{{name}}", "author": "Someone", "license": "MIT", {{extra}}
          "colors": { "foreground": "#C0CAF5", "background": "{{background}}", "cursor": "#C0CAF5", "selection": "#33467C",
                      "ansi": [ {{s_ansi}} ] } }
        """;

    private static string Theme(string id, string? dark, string? light = null) => ThemeTestHost.Theme(
        dark: dark is null ? """ "colors": {} """ : $$""" "suggestedTerminalScheme": "{{dark}}" """,
        light: light is null ? null : $$""" "suggestedTerminalScheme": "{{light}}" """, id: id);

    private static byte[] Zip(params (string Name, string Text)[] files) =>
        FakeThemeRepository.Zip(files.Select(file => (file.Name, Encoding.UTF8.GetBytes(file.Text))));

    private ManageThemesWindow Open()
    {
        var window = new ManageThemesWindow(_manager, _installed, id => _manager.Apply(id, _manager.Appearance), _schemes)
        {
            Confirm = (title, _, _) =>
            {
                _asked.Add(title);
                return Task.FromResult(_answer);
            },
            GetIndex = _repo.GetIndex,
            GetZip = _repo.GetZip,
            GetSchemeZip = _repo.GetSchemeZip,
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void SelectTab(ManageThemesWindow window, int index)
    {
        window.FindControl<TabControl>("Tabs")!.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
    }

    private static List<SchemeRow> Installed(ManageThemesWindow window) =>
        [.. window.FindControl<ListBox>("SchemeList")!.Items.Cast<SchemeRow>()];

    private static List<BrowseSchemeRow> Browse(ManageThemesWindow window) =>
        [.. window.FindControl<ListBox>("BrowseSchemeList")!.Items.Cast<BrowseSchemeRow>()];

    private static List<BrowseRow> BrowseThemes(ManageThemesWindow window) =>
        [.. window.FindControl<ListBox>("BrowseList")!.Items.Cast<BrowseRow>()];

    private static bool Shows(ManageThemesWindow window, string control) => window.FindControl<Control>(control)!.IsVisible;

    private static string? Said(ManageThemesWindow window) => window.FindControl<SelectableTextBlock>("ResultTitle")!.Text;

    private static string? Details(ManageThemesWindow window) => window.FindControl<SelectableTextBlock>("ResultDetails")!.Text;

    private string SchemeFolder(string id) => Path.Combine(_root, "terminal-schemes", id);

    // ─── Scheme zips ──────────────────────────────────────────────────────

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("prism-dark/")]
    public void ASchemeZip_IsRead_AtTheTopOrInAFolder(string folder)
    {
        var zip = Zip(($"{folder}scheme.json", Scheme("prism-dark", "Prism Dark")), ($"{folder}LICENSE.txt", "MIT License\n"));

        SchemePackage.IsSchemeZip(zip).Should().BeTrue();
        var package = SchemePackage.Read(new MemoryStream(zip), "prism-dark.zip", _logger);

        package.Scheme!.Name.Should().Be("Prism Dark");
        package.LicenseText.Should().Be("MIT License\n");
        package.Problems.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void AThemeZip_IsntASchemeZip()
    {
        SchemePackage.IsSchemeZip(Zip(("theme.json", "{}"), ("scheme.json", "{}"))).Should().BeFalse();
        SchemePackage.IsSchemeZip(Zip(("theme.json", "{}"))).Should().BeFalse();
        SchemePackage.IsSchemeZip([1, 2, 3]).Should().BeFalse();
    }

    [AvaloniaTheory]
    [InlineData("none", "it has no scheme.json")]
    [InlineData("two", "more than one scheme.json")]
    [InlineData("builtin", "a built-in scheme is called \"Dracula\"")]
    [InlineData("badid", "an ID may only have")]
    [InlineData("broken", "rejected")]
    public void ASchemeZip_IsRefused_WithTheReason(string kind, string reason)
    {
        var zip = kind switch
        {
            "none" => Zip(("README.md", "hi")),
            "two" => Zip(("a/scheme.json", Scheme("a", "A")), ("b/scheme.json", Scheme("b", "B"))),
            "builtin" => Zip(("scheme.json", Scheme("my-dracula", "Dracula"))),
            "badid" => Zip(("scheme.json", Scheme("Bad_ID", "Bad"))),
            _ => Zip(("scheme.json", "{")),
        };

        var package = SchemePackage.Read(new MemoryStream(zip), "x.zip", _logger);

        package.Scheme.Should().BeNull();
        string.Join(" ", package.Problems).Should().Contain(reason);
    }

    [AvaloniaFact]
    public void ABadLicence_IsAProblem_ButTheSchemeStays()
    {
        var package = SchemePackage.Read(new MemoryStream(Zip(("scheme.json", Scheme("a", "A")), ("LICENSE.txt", "hidden\u200Btext"))), "a.zip", _logger);

        package.Scheme.Should().NotBeNull();
        package.LicenseFile.Should().BeNull();
        package.Problems.Should().ContainSingle().Which.Should().Contain("no licence text");
    }

    // ─── Installing and removing on disk ──────────────────────────────────

    private SchemePackage Package(string id, string name, string? license = "MIT License\n", string background = "#1A1B26")
    {
        List<(string, string)> files = [("scheme.json", Scheme(id, name, background))];
        if (license is not null) files.Add(("LICENSE.txt", license));
        return SchemePackage.Read(new MemoryStream(Zip([.. files])), id + ".zip", _logger);
    }

    [AvaloniaFact]
    public void Install_WritesTheFiles_AndAnUpdateWithoutALicenceDropsTheOldOne()
    {
        _schemes.Install(Package("prism-dark", "Prism Dark"));

        File.Exists(Path.Combine(SchemeFolder("prism-dark"), "scheme.json")).Should().BeTrue();
        File.ReadAllText(Path.Combine(SchemeFolder("prism-dark"), "LICENSE.txt")).Should().Be("MIT License\n");
        _schemes.Load().Should().ContainSingle().Which.Name.Should().Be("Prism Dark");

        _schemes.Install(Package("prism-dark", "Prism Dark", license: null));

        File.Exists(Path.Combine(SchemeFolder("prism-dark"), "LICENSE.txt")).Should().BeFalse();
        Directory.GetFiles(SchemeFolder("prism-dark")).Should().ContainSingle("no staged file is left behind");
    }

    [AvaloniaFact]
    public void Delete_RemovesTheFiles_AndLeavesAFolderWithOtherFiles()
    {
        _schemes.Install(Package("a", "A"));
        _schemes.Install(Package("b", "B"));
        File.WriteAllText(Path.Combine(SchemeFolder("b"), "notes.txt"), "mine");

        _schemes.Delete("a");
        _schemes.Delete("b");

        Directory.Exists(SchemeFolder("a")).Should().BeFalse();
        Directory.GetFiles(SchemeFolder("b")).Select(Path.GetFileName).Should().Equal("notes.txt");
        _schemes.Load().Should().BeEmpty();
    }

    [AvaloniaFact]
    public void Matches_ComparesTheFilesWithTheIndex()
    {
        _repo.AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"));
        var entry = _repo.Index.Schemes.Single();
        _schemes.Matches(entry).Should().BeFalse("it isn't installed");

        _schemes.Install(SchemePackage.Read(new MemoryStream(_repo.SchemeZip("prism-dark")), "prism-dark.zip", _logger));
        _schemes.Matches(entry).Should().BeTrue();

        File.AppendAllText(Path.Combine(SchemeFolder("prism-dark"), "LICENSE.txt"), "changed");
        _schemes.Matches(entry).Should().BeFalse();
    }

    // ─── The window ───────────────────────────────────────────────────────

    [AvaloniaFact]
    public void TheSwitch_ShowsTheSchemes_OnBothTabs()
    {
        _schemes.Install(Package("prism-dark", "Prism Dark"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        var window = Open();

        Shows(window, "ThemeList").Should().BeTrue();
        window.FindControl<RadioButton>("InstalledSchemesSwitch")!.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Shows(window, "SchemeList").Should().BeTrue();
        Shows(window, "ThemeList").Should().BeFalse();
        window.FindControl<RadioButton>("BrowseSchemesSwitch")!.IsChecked.Should().BeTrue("the choice holds on Browse too");
        var rows = Installed(window);
        rows.Select(r => r.Name).Should().Equal([.. TerminalColorScheme.BuiltIn.Select(s => s.Name), "Prism Dark"]);
        rows[0].CanRemove.Should().BeFalse();
        rows[^1].CanRemove.Should().BeTrue();
        rows[^1].HasLicense.Should().BeTrue();
        rows[^1].Details.Should().Be("Installed · by Someone · MIT");
        rows[^1].Strip.Should().HaveCount(18, "the background, the foreground and 16 colours");
        rows[^1].AccessibleName.Should().Be("Prism Dark, Installed · by Someone · MIT");
        window.Close();
    }

    [AvaloniaFact]
    public void Browse_ListsTheRepositorysSchemes_AndInstallsOne()
    {
        _repo.Add("a", Theme("a", null))
            .AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"))
            .AddScheme("broken", "{")
            .AddScheme("not-mine", Scheme("not-mine", "Nord"));
        var window = Open().AtBrowseSchemes();
        Dispatcher.UIThread.RunJobs();

        Shows(window, "BrowseSchemeList").Should().BeTrue();
        Shows(window, "BrowseList").Should().BeFalse();
        var row = Browse(window).Should().ContainSingle().Subject;
        row.Name.Should().Be("Prism Dark");
        row.CanInstall.Should().BeTrue();
        window.FindControl<TextBlock>("LeftOutText")!.Text.Should().Be("2 terminal schemes aren't listed, because this version of PolyTerm can't use them.");

        window.InstallSchemeAsync(row).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        Said(window).Should().StartWith("The terminal scheme \"Prism Dark\" was installed.");
        App.TerminalSchemes.Get("Prism Dark").Should().NotBeNull("the app has the new list");
        row.IsInstalled.Should().BeTrue();
        row.CanInstall.Should().BeFalse();
        _repo.Requests.Should().Equal("index", "scheme:prism-dark");
        window.Close();
    }

    [AvaloniaFact]
    public void AChangedInstalledScheme_OffersAnUpdate_AfterAsking()
    {
        _repo.Add("a", Theme("a", null)).AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"));
        _schemes.Install(Package("prism-dark", "Prism Dark", background: "#000000"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        var window = Open().AtBrowseSchemes();
        Dispatcher.UIThread.RunJobs();
        var row = Browse(window).Single();
        row.CanUpdate.Should().BeTrue();
        row.AccessibleName.Should().EndWith("Update available");

        _answer = false;
        window.InstallSchemeAsync(row).GetAwaiter().GetResult();
        App.TerminalSchemes.Get("Prism Dark")!.Background.Should().Be(Avalonia.Media.Color.Parse("#000000"), "nothing changed when the answer was no");

        _answer = true;
        window.InstallSchemeAsync(row).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        _asked.Should().Equal("Update Terminal Scheme", "Update Terminal Scheme");
        Said(window).Should().StartWith("The terminal scheme \"Prism Dark\" was updated.");
        App.TerminalSchemes.Get("Prism Dark")!.Background.Should().Be(Avalonia.Media.Color.Parse("#1A1B26"));
        row.IsInstalled.Should().BeTrue();
        window.Close();
    }

    [AvaloniaFact]
    public void ASchemeWhoseNameAnotherInstalledSchemeHas_IsntInstalled()
    {
        _repo.Add("a", Theme("a", null)).AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"));
        _schemes.Install(Package("my-copy", "Prism Dark"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        var window = Open().AtBrowseSchemes();
        Dispatcher.UIThread.RunJobs();

        window.InstallSchemeAsync(Browse(window).Single()).GetAwaiter().GetResult();

        Said(window).Should().Be("\"Prism Dark\" couldn't be installed.");
        Details(window).Should().Contain("the installed scheme \"my-copy\" is already called \"Prism Dark\"");
        Directory.Exists(SchemeFolder("prism-dark")).Should().BeFalse();
        window.Close();
    }

    [AvaloniaFact]
    public void TheSchemeInUse_IsMarked_AndFollowsTheThemesVariant()
    {
        _schemes.Install(Package("prism-dark", "Prism Dark"));
        _schemes.Install(Package("prism-light", "Prism Light", background: "#EFF1F5"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        App.Settings.TerminalColorScheme = null;
        _manager.Add(ThemeTestHost.Load(Theme("prism", "Prism Dark", "Prism Light"), _logger)!);
        _manager.Apply("prism", ThemeManager.Dark);
        var window = Open();
        window.ShowKind(schemes: true);

        string InUse() => Installed(window).Single(r => r.InUse).Name;

        InUse().Should().Be("Prism Dark");
        Installed(window).Single(r => r.InUse).AccessibleName.Should().EndWith(", In use");

        _manager.Apply("prism", ThemeManager.Light);
        Dispatcher.UIThread.RunJobs();
        InUse().Should().Be("Prism Light");

        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.Dark);
        Dispatcher.UIThread.RunJobs();
        InUse().Should().Be(TerminalColorScheme.DefaultName, "the default theme suggests no scheme");
        window.Close();
    }

    [AvaloniaFact]
    public void TheAppWideChoice_WinsOverTheTheme_AndAMissingOneMarksTheDefault()
    {
        _schemes.Install(Package("prism-dark", "Prism Dark"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        _manager.Add(ThemeTestHost.Load(Theme("prism", "Prism Dark"), _logger)!);
        _manager.Apply("prism", ThemeManager.Dark);

        App.Settings.TerminalColorScheme = "Nord";
        var window = Open();
        Installed(window).Single(r => r.InUse).Name.Should().Be("Nord");
        window.Close();

        App.Settings.TerminalColorScheme = "Gone";
        window = Open();
        Installed(window).Single(r => r.InUse).Name.Should().Be(TerminalColorScheme.DefaultName);
        window.Close();
    }

    [AvaloniaFact]
    public void RemovingAScheme_AsksFirst_AndKeepsTheSettingThatNamesIt()
    {
        _schemes.Install(Package("prism-dark", "Prism Dark"));
        App.TerminalSchemes = new TerminalSchemes(_schemes.Load());
        App.Settings.TerminalColorScheme = "Prism Dark";
        var window = Open();
        window.ShowKind(schemes: true);
        var row = Installed(window)[^1];

        _answer = false;
        window.RemoveSchemeAsync(row).GetAwaiter().GetResult();
        Directory.Exists(SchemeFolder("prism-dark")).Should().BeTrue();

        _answer = true;
        window.RemoveSchemeAsync(row).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        _asked.Should().Equal("Remove Terminal Scheme", "Remove Terminal Scheme");
        Directory.Exists(SchemeFolder("prism-dark")).Should().BeFalse();
        Said(window).Should().Be("The terminal scheme \"Prism Dark\" was removed.");
        Installed(window).Select(r => r.Name).Should().NotContain("Prism Dark");
        App.TerminalSchemes.Exists("Prism Dark").Should().BeFalse();
        App.Settings.TerminalColorScheme.Should().Be("Prism Dark", "the choice comes back if it is installed again");
        window.Close();
    }

    [AvaloniaFact]
    public void AThemeRow_SaysWhichSchemesItBrings_AndInstallingItInstallsThem()
    {
        _repo.Add("prism", Theme("prism", "Prism Dark", "prism light"))
            .Add("plain", Theme("plain", "Nord"))
            .AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"))
            .AddScheme("prism-light", Scheme("prism-light", "Prism Light", "#EFF1F5"));
        var window = Open();
        SelectTab(window, 1);
        var rows = BrowseThemes(window);
        var prism = rows.Single(r => r.Id == "prism");

        prism.Brings.Should().Be("Brings the terminal schemes \"Prism Dark\" and \"Prism Light\"");
        prism.AccessibleName.Should().EndWith(prism.Brings);
        rows.Single(r => r.Id == "plain").Brings.Should().BeNull("a built-in scheme comes with no download");

        window.InstallAsync(prism).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        Said(window).Should().Be("\"prism\" was installed, with the terminal schemes \"Prism Dark\" and \"Prism Light\".");
        _schemes.Load().Select(s => s.Name).Should().Equal("Prism Dark", "Prism Light");
        App.TerminalSchemes.Exists("Prism Light").Should().BeTrue();
        Browse(window).Should().OnlyContain(r => r.IsInstalled);
        window.Close();
    }

    [AvaloniaFact]
    public void InstallingATheme_SkipsSchemesAlreadyInstalled_AndSaysWhichCouldntBeDownloaded()
    {
        _repo.Add("prism", Theme("prism", "Prism Dark", "Prism Light"))
            .AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"))
            .AddScheme("prism-light", Scheme("prism-light", "Prism Light", "#EFF1F5"));
        _schemes.Install(SchemePackage.Read(new MemoryStream(_repo.SchemeZip("prism-dark")), "prism-dark.zip", _logger));
        _repo.ZipAnswer = id => id == "scheme:prism-light" ? [1, 2, 3] : null;
        var window = Open();
        SelectTab(window, 1);

        window.InstallAsync(BrowseThemes(window).Single()).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        _repo.Requests.Should().NotContain("scheme:prism-dark", "it is installed as the repository has it");
        Said(window).Should().Be("\"prism\" was installed, but not everything in it can be used:");
        Details(window).Should().Contain("The terminal scheme \"Prism Light\" couldn't be downloaded:");
        _installed.Contains("prism").Should().BeTrue("a scheme that failed doesn't undo the theme");
        window.Close();
    }

    [AvaloniaFact]
    public void RemovingATheme_LeavesItsSchemesInstalled()
    {
        _repo.Add("prism", Theme("prism", "Prism Dark")).AddScheme("prism-dark", Scheme("prism-dark", "Prism Dark"));
        var window = Open();
        SelectTab(window, 1);
        window.InstallAsync(BrowseThemes(window).Single()).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
        SelectTab(window, 0);
        var themeRow = window.FindControl<ListBox>("ThemeList")!.Items.Cast<ThemeRow>().Single(r => r.Id == "prism");

        window.RemoveAsync(themeRow).GetAwaiter().GetResult();

        _installed.Contains("prism").Should().BeFalse();
        _schemes.Contains("prism-dark").Should().BeTrue();
        App.TerminalSchemes.Exists("Prism Dark").Should().BeTrue();
        window.Close();
    }

    [AvaloniaFact]
    public void ImportFromZip_TakesASchemeZip_AndShowsTheSchemes()
    {
        var window = Open();
        var zip = Zip(("prism-dark/scheme.json", Scheme("prism-dark", "Prism Dark")), ("prism-dark/LICENSE.txt", "MIT License\n"));

        window.ImportAsync(new MemoryStream(zip), "prism-dark.zip").GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();

        Said(window).Should().StartWith("The terminal scheme \"Prism Dark\" was installed.");
        window.ShowingSchemes.Should().BeTrue();
        Installed(window)[^1].Name.Should().Be("Prism Dark");
        _schemes.Contains("prism-dark").Should().BeTrue();

        window.ImportAsync(new MemoryStream(zip), "prism-dark.zip").GetAwaiter().GetResult();
        _asked.Should().Equal("Replace Terminal Scheme");
        window.Close();
    }

    [AvaloniaFact]
    public void ImportFromZip_StillTakesAThemeZip()
    {
        var window = Open();
        window.ShowKind(schemes: true);

        window.ImportAsync(new MemoryStream(Zip(("theme.json", Theme("mine", null)))), "mine.zip").GetAwaiter().GetResult();

        Said(window).Should().Be("\"mine\" was installed.");
        window.ShowingSchemes.Should().BeFalse("the theme is in the themes list");
        window.Close();
    }

    [AvaloniaFact]
    public void TerminalAppearance_GetMore_ListsWhatWasInstalled_AndKeepsTheChoice()
    {
        App.Settings.TerminalColorScheme = "Prism Dark";
        var window = new TerminalAppearanceWindow
        {
            OpenGetMore = _ =>
            {
                _schemes.Install(Package("prism-dark", "Prism Dark"));
                App.SetTerminalSchemes(new TerminalSchemes(_schemes.Load()));
                return Task.CompletedTask;
            },
        };
        window.FindControl<ComboBox>("SchemeCombo")!.SelectedItem.Should().Be("Prism Dark (not installed)");

        window.GetMoreAsync().GetAwaiter().GetResult();

        var combo = window.FindControl<ComboBox>("SchemeCombo")!;
        combo.Items.Cast<string>().Should().Contain("Prism Dark").And.NotContain("Prism Dark (not installed)");
        combo.SelectedItem.Should().Be("Prism Dark");
        window.SchemeToSave.Should().Be("Prism Dark");
    }
}
