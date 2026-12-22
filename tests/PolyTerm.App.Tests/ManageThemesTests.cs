using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Importing themes from zip files, removing them, and the Manage Themes window (issue #562).</summary>
public sealed class ManageThemesTests : IDisposable
{
    private const string Icons = """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "paths": ["M1 1h2"] } } }""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-manage-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;
    private readonly List<string> _chosen = [];
    private readonly List<string> _asked = [];
    private bool _answer = true;

    public ManageThemesTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(ThemesFolder, baseColors, _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
    }

    private string ThemesFolder => Path.Combine(_root, "themes");

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Theme(string id = "mine", string icons = "classic", string chrome = "#202040") =>
        ThemeTestHost.Theme(dark: $$""" "colors": { "Fluent.ChromeBackground": "{{chrome}}" } """, id: id, icons: icons);

    private static MemoryStream Zip(params (string Path, string Text)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        stream.Position = 0;
        return stream;
    }

    private ManageThemesWindow Open()
    {
        var window = new ManageThemesWindow(_manager, _installed, id =>
        {
            _chosen.Add(id);
            _manager.Apply(id, _manager.Appearance);
        })
        {
            Confirm = (title, _, _) =>
            {
                _asked.Add(title);
                return Task.FromResult(_answer);
            },
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static List<ThemeRow> Rows(ManageThemesWindow window) =>
        [.. window.FindControl<ListBox>("ThemeList")!.Items.Cast<ThemeRow>()];

    private static string Result(ManageThemesWindow window) =>
        window.FindControl<SelectableTextBlock>("ResultTitle")!.Text + "|" + window.FindControl<SelectableTextBlock>("ResultDetails")!.Text;

    private static bool Has(ManageThemesWindow window, string kind) =>
        window.FindControl<Border>("ResultPanel")!.Classes.Contains(kind);

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("my theme/")]
    public void AZip_WithTheThemeAtTheTopOrInAFolder_Installs_AndLoadsAgain(string prefix)
    {
        var package = _installed.ReadZip(Zip(
            (prefix + "theme.json", Theme(icons: "./icons.json")), (prefix + "icons.json", Icons),
            (prefix + "screenshot.png", "x"), ("../../escaped.txt", "x"), ("__MACOSX/._theme.json", "x")), "a.zip");

        package.Problems.Should().BeEmpty();
        _installed.Install(package);

        Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(ThemesFolder, p))
            .Should().BeEquivalentTo(".", "mine", Path.Combine("mine", "theme.json"), Path.Combine("mine", "icons.json"));
        _installed.Load().Should().ContainSingle().Which.Icons!.Id.Should().Be("own");
    }

    [AvaloniaFact]
    public void ZipsThatCantBeUsed_AreRefusedWithTheReason()
    {
        void Refused(Stream zip, string reason)
        {
            var package = _installed.ReadZip(zip, "a.zip");
            package.Theme.Should().BeNull(reason);
            package.Problems.Should().ContainSingle().Which.Should().StartWith("Theme a.zip was rejected: ").And.Contain(reason);
        }

        Refused(new MemoryStream("not a zip"u8.ToArray()), "isn't a zip file");
        Refused(Zip(("readme.txt", "x")), "no theme.json");
        Refused(Zip(("a/b/theme.json", Theme())), "no theme.json");
        Refused(Zip(("a/theme.json", Theme()), ("b/theme.json", Theme())), "more than one");
        Refused(Zip(("theme.json", Theme("polyterm"))), "built-in");
        Refused(Zip(("theme.json", Theme("../up"))), "a-z");
        Refused(Zip(("theme.json", new string(' ', ThemeLoader.MaxFileBytes + 1))), "larger than");
        Refused(new MemoryStream(new byte[ThemePackage.MaxZipBytes + 1]), "16 MiB");
        Directory.Exists(_root).Should().BeFalse();
    }

    [AvaloniaFact]
    public void ReplacingAndDeleting_LeaveOtherFilesAlone()
    {
        _installed.Install(_installed.ReadZip(Zip(("theme.json", Theme(icons: "./icons.json")), ("icons.json", Icons)), "a.zip"));
        var mine = Path.Combine(ThemesFolder, "mine");
        File.WriteAllText(Path.Combine(mine, "notes.txt"), "mine");

        _installed.Install(_installed.ReadZip(Zip(("theme.json", Theme())), "b.zip"));
        Directory.GetFiles(mine).Select(Path.GetFileName).Should().BeEquivalentTo("theme.json", "notes.txt");

        _installed.Delete("mine");
        Directory.GetFiles(mine).Select(Path.GetFileName).Should().Equal("notes.txt");
        _installed.Contains("mine").Should().BeFalse();

        _installed.Invoking(i => i.Delete("..")).Should().Throw<ArgumentException>();
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALinkedThemeFolder_LosesTheLink_NotWhatItPointsTo(bool replace)
    {
        // Making a link needs a privilege on Windows.
        if (OperatingSystem.IsWindows()) return;
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var original = Theme();
        File.WriteAllText(Path.Combine(source, "theme.json"), original);
        Directory.CreateDirectory(ThemesFolder);
        Directory.CreateSymbolicLink(Path.Combine(ThemesFolder, "mine"), source);
        _installed.Contains("mine").Should().BeTrue();

        if (replace) _installed.Install(_installed.ReadZip(Zip(("theme.json", Theme(chrome: "#402020"))), "a.zip"));
        else _installed.Delete("mine");

        File.ReadAllText(Path.Combine(source, "theme.json")).Should().Be(original);
        _installed.Contains("mine").Should().Be(replace);
    }

    [AvaloniaFact]
    public async Task Importing_ListsTheThemeWithoutSwitching_AndUseSwitches()
    {
        var window = Open();
        Rows(window).Where(r => r.InUse).Select(r => r.Id).Should().Equal("polyterm");
        Rows(window).Should().OnlyContain(r => !r.CanRemove);

        await window.ImportAsync(Zip(("theme.json", Theme())), "a.zip");
        Dispatcher.UIThread.RunJobs();

        Result(window).Should().Be("\"mine\" was installed.|");
        _manager.Current.Id.Should().Be("polyterm");
        _asked.Should().BeEmpty();
        Rows(window)[^1].Should().BeEquivalentTo(new { Id = "mine", CanRemove = true, InUse = false, Details = "Installed · Dark" });

        var use = window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Content as string == "Use" && b.DataContext is ThemeRow { Id: "mine" });
        use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        _chosen.Should().Equal("mine");
        Rows(window).Where(r => r.InUse).Select(r => r.Id).Should().Equal("mine");
        window.Close();
    }

    private static string ThemeNaming(string? dark, string? light, string id = "mine") =>
        ThemeTestHost.Theme(
            dark: dark is null ? null : $$""" "suggestedTerminalScheme": "{{dark}}" """,
            light: light is null ? null : $$""" "suggestedTerminalScheme": "{{light}}" """,
            id: id);

    private static string? NoticeShown(ManageThemesWindow window, string id) => Rows(window).Single(r => r.Id == id).SchemeNotice;

    [AvaloniaFact]
    public async Task TheNotice_IsInTheThemesRow_AndGoesWhenTheSchemeIsInstalled()
    {
        var original = App.TerminalSchemes;
        try
        {
            App.TerminalSchemes = TerminalSchemes.BuiltInOnly;
            var window = Open();
            await window.ImportAsync(Zip(("theme.json", ThemeNaming("Prism Dark", null))), "a.zip"); // selects, and scrolls to, its row
            Dispatcher.UIThread.RunJobs();

            List<TextBlock> Notices() => [.. window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text?.StartsWith("Terminal scheme", StringComparison.Ordinal) == true
                            && t.Text.Contains("installed", StringComparison.Ordinal))];

            Notices().Should().ContainSingle().Which.Text.Should().Be(
                "Terminal scheme \"Prism Dark\" isn't installed; terminals use the default until it is.");

            App.SetTerminalSchemes(new TerminalSchemes([TerminalSchemeTests.Scheme("Prism Dark")]));
            Dispatcher.UIThread.RunJobs();
            Notices().Should().BeEmpty();
            window.Close();
        }
        finally
        {
            App.TerminalSchemes = original;
        }
    }

    [AvaloniaFact]
    public async Task AnImportedTheme_NamingSchemesThatArentInstalled_SaysSoUntilTheyAre()
    {
        var original = App.TerminalSchemes;
        try
        {
            App.TerminalSchemes = TerminalSchemes.BuiltInOnly;
            var window = Open();

            await window.ImportAsync(Zip(("theme.json", ThemeNaming("Prism Dark", "prism light", "both"))), "a.zip");
            await window.ImportAsync(Zip(("theme.json", ThemeNaming("Prism Dark", "PRISM DARK", "same"))), "b.zip");
            await window.ImportAsync(Zip(("theme.json", ThemeNaming("Nord", "dracula", "builtin"))), "c.zip");
            await window.ImportAsync(Zip(("theme.json", ThemeNaming("Prism Dark", null, "dark-only"))), "d.zip");
            await window.ImportAsync(Zip(("theme.json", Theme(id: "none"))), "e.zip");

            NoticeShown(window, "both").Should().Be(
                "Terminal schemes \"Prism Dark\" and \"prism light\" aren't installed; terminals use the default until they are.");
            NoticeShown(window, "same").Should().Be(
                "Terminal scheme \"Prism Dark\" isn't installed; terminals use the default until it is.", "each missing scheme is named once");
            NoticeShown(window, "dark-only").Should().Be(
                "Terminal scheme \"Prism Dark\" isn't installed; terminals use the default until it is.");
            NoticeShown(window, "builtin").Should().BeNull("built-in schemes are always there");
            NoticeShown(window, "none").Should().BeNull();
            Rows(window).Single(r => r.Id == "none").AccessibleName.Should().NotContain("Terminal scheme");
            Rows(window).Single(r => r.Id == "same").AccessibleName.Should().EndWith("isn't installed; terminals use the default until it is.");

            // One of the two is installed, then the other (issue #674).
            App.SetTerminalSchemes(new TerminalSchemes([TerminalSchemeTests.Scheme("Prism Light")]));
            NoticeShown(window, "both").Should().Be(
                "Terminal scheme \"Prism Dark\" isn't installed; terminals use the default until it is.");
            App.SetTerminalSchemes(new TerminalSchemes([TerminalSchemeTests.Scheme("Prism Light"), TerminalSchemeTests.Scheme("Prism Dark", "prism-dark")]));
            NoticeShown(window, "both").Should().BeNull();
            NoticeShown(window, "same").Should().BeNull();
            window.Close();
        }
        finally
        {
            App.TerminalSchemes = original;
        }
    }

    [AvaloniaFact]
    public async Task Importing_ShowsWhatWasDroppedOrIgnored_AndWhyAThemeWasRefused()
    {
        var window = Open();
        var json = Theme(chrome: "#FFFFFF").Replace("\"variants\"", "\"colours\": {}, \"variants\"");

        await window.ImportAsync(Zip(("theme.json", json)), "a.zip");
        Has(window, "warning").Should().BeTrue();
        Result(window).Should().Contain("Fluent.ChromeBackground").And.Contain("contrast").And.Contain("\"colours\" isn't used");

        await window.ImportAsync(Zip(("theme.json", "{")), "b.zip");
        Has(window, "warning").Should().BeFalse();
        Has(window, "error").Should().BeTrue();
        Result(window).Should().StartWith("b.zip wasn't imported.|Theme b.zip was rejected");
        window.Close();
    }

    [AvaloniaFact]
    public async Task ImportingOverAnInstalledTheme_AsksFirst()
    {
        var window = Open();
        await window.ImportAsync(Zip(("theme.json", Theme())), "a.zip");
        var first = _manager.Find("mine");

        _answer = false;
        await window.ImportAsync(Zip(("theme.json", Theme(chrome: "#402020"))), "b.zip");
        _asked.Should().Equal("Replace Theme");
        _manager.Find("mine").Should().BeSameAs(first);

        _answer = true;
        await window.ImportAsync(Zip(("theme.json", Theme(chrome: "#402020"))), "b.zip");
        _manager.Find("mine").Should().NotBeSameAs(first);
        Rows(window).Count(r => r.Id == "mine").Should().Be(1);
        window.Close();
    }

    [AvaloniaFact]
    public async Task RemovingTheThemeInUse_AsksFirst_ThenChoosesTheDefault()
    {
        var window = Open();
        await window.ImportAsync(Zip(("theme.json", Theme())), "a.zip");
        _manager.Apply("mine", ThemeManager.Dark);
        ThemeRow Mine() => Rows(window).Single(r => r.Id == "mine");

        _answer = false;
        await window.RemoveAsync(Mine());
        _installed.Contains("mine").Should().BeTrue();

        _answer = true;
        await window.RemoveAsync(Mine());
        _chosen.Should().Equal(["polyterm"], "the app has to save that choice");
        _installed.Contains("mine").Should().BeFalse();
        Rows(window).Select(r => r.Id).Should().Equal(BuiltInThemes.Ids);
        Rows(window)[0].InUse.Should().BeTrue();
        window.Close();
    }

    [AvaloniaFact]
    public void ManageThemes_IsLastInTheMenuAndThePalette()
    {
        var opened = 0;
        var root = new MenuItem();
        var menu = new ThemeMenu(root, _manager, _ => { }, _ => { }, () => opened++);

        var item = (MenuItem)root.Items[^1]!;
        item.Header.Should().Be("_Manage Themes…");
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.PaletteCommands().Last().Execute();

        opened.Should().Be(2);
    }
}
