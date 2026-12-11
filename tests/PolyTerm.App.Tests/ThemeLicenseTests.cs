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

/// <summary>A licence file per theme: reading it, installing, updating and removing it, and showing it in Manage Themes (issue #576).</summary>
public sealed class ThemeLicenseTests : IDisposable
{
    private const string Mit = "The MIT License\n\nPermission is hereby granted, free of charge...\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-licence-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;
    private readonly List<(string Title, string Text)> _shown = [];

    public ThemeLicenseTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(ThemesFolder, baseColors, _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
    }

    private string ThemesFolder => Path.Combine(_root, "themes");

    private string Mine => Path.Combine(ThemesFolder, "mine");

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Theme(string id = "mine") =>
        ThemeTestHost.Theme(dark: """ "colors": { "Fluent.ChromeBackground": "#202040" } """, id: id);

    private static MemoryStream Zip(params (string Path, byte[] Bytes)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in files)
            {
                using var entry = archive.CreateEntry(path).Open();
                entry.Write(bytes);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private ThemePackage Read(string? license, string prefix = "", string id = "mine") =>
        _installed.ReadZip(license is null
            ? Zip((prefix + "theme.json", Text(Theme(id))))
            : Zip((prefix + "theme.json", Text(Theme(id))), (prefix + "LICENSE.txt", Text(license))), "a.zip");

    private string[] Files() => Directory.Exists(ThemesFolder)
        ? [.. Directory.GetFileSystemEntries(ThemesFolder, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(ThemesFolder, path).Replace('\\', '/')).Order(StringComparer.Ordinal)]
        : [];

    [AvaloniaTheory]
    [InlineData("")]
    [InlineData("my theme/")]
    public void AZip_WithALicenceFile_ReadsItsText(string prefix)
    {
        var package = Read(Mit, prefix);

        package.Problems.Should().BeEmpty();
        package.LicenseText.Should().Be(Mit);
        package.LicenseFile!.Value.ToArray().Should().Equal(Text(Mit));
    }

    [AvaloniaFact]
    public void AZip_WithoutOne_HasNoLicenceText_AndNoProblem()
    {
        var package = Read(null);

        package.Theme.Should().NotBeNull();
        package.LicenseText.Should().BeNull();
        package.LicenseFile.Should().BeNull();
        package.Problems.Should().BeEmpty();
    }

    [AvaloniaFact]
    public void OnlyTheFileBesideThemeJson_WithTheExactName_IsRead()
    {
        var package = _installed.ReadZip(Zip(
            ("a/theme.json", Text(Theme())), ("license.txt", Text(Mit)), ("a/license.txt", Text(Mit)), ("a/docs/LICENSE.txt", Text(Mit)),
            ("LICENSE.txt", Text(Mit)), ("a/LICENSE.md", Text(Mit))), "a.zip");

        package.LicenseText.Should().BeNull();
        package.Problems.Should().BeEmpty();
    }

    [AvaloniaTheory]
    [InlineData("", "is empty")]
    [InlineData(" \n\n", "is empty")]
    [InlineData("MIT\u001b[2J", "control")]
    [InlineData("MIT‮terces", "invisible")]
    public void ALicenceThatIsNotPlainText_IsLeftOut_WithAReason_AndTheThemeStillLoads(string license, string reason)
    {
        var package = Read(license);

        package.Theme.Should().NotBeNull();
        package.LicenseText.Should().BeNull();
        package.LicenseFile.Should().BeNull();
        package.Problems.Should().ContainSingle().Which.Should().Contain("LICENSE.txt").And.Contain(reason).And.Contain("no licence text");
    }

    [AvaloniaFact]
    public void ALicenceThatIsNotUtf8_OrTooLarge_IsLeftOut_WithAReason()
    {
        var notText = _installed.ReadZip(Zip(("theme.json", Text(Theme())), ("LICENSE.txt", [0x4D, 0xFF, 0xFE])), "a.zip");
        notText.Theme.Should().NotBeNull();
        notText.Problems.Should().ContainSingle().Which.Should().Contain("UTF-8");

        var tooBig = Read(new string('a', ThemeLicense.MaxBytes + 1));
        tooBig.Theme.Should().NotBeNull();
        tooBig.LicenseText.Should().BeNull();
        tooBig.Problems.Should().ContainSingle().Which.Should().Contain("larger than 65536");

        Read(new string('a', ThemeLicense.MaxBytes)).LicenseText.Should().HaveLength(ThemeLicense.MaxBytes);
    }

    [AvaloniaFact]
    public void ALicenceWithAByteOrderMark_IsRead_WithoutIt()
    {
        var package = _installed.ReadZip(Zip(("theme.json", Text(Theme())), ("LICENSE.txt", [0xEF, 0xBB, 0xBF, .. Text(Mit)])), "a.zip");

        package.Problems.Should().BeEmpty();
        package.LicenseText.Should().Be(Mit);
    }

    [AvaloniaFact]
    public void ARefusedTheme_HasNoLicence()
    {
        var package = _installed.ReadZip(Zip(("theme.json", Text("{")), ("LICENSE.txt", Text(Mit))), "a.zip");

        package.Theme.Should().BeNull();
        package.LicenseText.Should().BeNull();
    }

    [AvaloniaFact]
    public void Install_WritesTheLicence_AndRemoveDeletesIt()
    {
        _installed.Install(Read(Mit));

        Files().Should().Equal("mine", "mine/LICENSE.txt", "mine/theme.json");
        File.ReadAllText(Path.Combine(Mine, "LICENSE.txt")).Should().Be(Mit);
        _installed.HasLicense("mine").Should().BeTrue();
        _installed.ReadLicense("mine").Should().Be((Mit, null));

        _installed.Delete("mine");
        Files().Should().BeEmpty();
        _installed.HasLicense("mine").Should().BeFalse();
    }

    [AvaloniaFact]
    public void ATheme_WithoutALicence_InstallsAsBefore()
    {
        _installed.Install(Read(null));

        Files().Should().Equal("mine", "mine/theme.json");
        _installed.HasLicense("mine").Should().BeFalse();
        _installed.ReadLicense("mine").Should().Be((null, null));
        _installed.Load("mine").Should().NotBeNull();
    }

    [AvaloniaFact]
    public void AChangedLicence_IsADifference_AndUpdateReplacesIt()
    {
        _installed.Install(Read(Mit));
        _installed.Matches(Read(Mit)).Should().BeTrue();

        var changed = Read(Mit + "Copyright (c) Someone\n");
        _installed.Matches(changed).Should().BeFalse();
        _installed.Install(changed);

        _installed.Matches(changed).Should().BeTrue();
        _installed.ReadLicense("mine").Text.Should().EndWith("Someone\n");
        Directory.GetFiles(Mine, "*.tmp").Should().BeEmpty();
    }

    [AvaloniaFact]
    public void ALicence_GainedOrLost_IsADifference()
    {
        _installed.Install(Read(null));
        _installed.Matches(Read(null)).Should().BeTrue();
        _installed.Matches(Read(Mit)).Should().BeFalse();

        _installed.Install(Read(Mit));
        _installed.Matches(Read(null)).Should().BeFalse();

        _installed.Install(Read(null));
        Files().Should().Equal("mine", "mine/theme.json");
    }

    [AvaloniaFact]
    public void ALicence_ThatIsALink_IsNotTheSame_AndIsNotFollowed()
    {
        _installed.Install(Read(null));
        var elsewhere = Path.Combine(_root, "elsewhere.txt");
        File.WriteAllText(elsewhere, Mit);
        File.CreateSymbolicLink(Path.Combine(Mine, "LICENSE.txt"), elsewhere);

        _installed.Matches(Read(Mit)).Should().BeFalse();
        var (text, problem) = _installed.ReadLicense("mine");
        text.Should().BeNull();
        problem.Should().Contain("link");

        // Installing puts the theme's own file in the link's place, and the file it pointed at is as it was.
        _installed.Install(Read(Mit + "more\n"));
        File.ReadAllText(elsewhere).Should().Be(Mit);
        new FileInfo(Path.Combine(Mine, "LICENSE.txt")).LinkTarget.Should().BeNull();
        _installed.ReadLicense("mine").Text.Should().EndWith("more\n");
    }

    [AvaloniaFact]
    public void AnInstalledLicence_ThatCantBeShown_SaysWhy_AndTheThemeStillLoads()
    {
        _installed.Install(Read(null));
        File.WriteAllBytes(Path.Combine(Mine, "LICENSE.txt"), [0x4D, 0xFF]);

        _installed.HasLicense("mine").Should().BeTrue();
        _installed.ReadLicense("mine").Should().Match<(string? Text, string? Problem)>(r => r.Text == null && r.Problem!.Contains("UTF-8"));

        File.WriteAllText(Path.Combine(Mine, "LICENSE.txt"), new string('a', ThemeLicense.MaxBytes + 1));
        _installed.ReadLicense("mine").Problem.Should().Contain("LICENSE.txt").And.Contain("larger");
        _installed.Load("mine").Should().NotBeNull();
    }

    [AvaloniaTheory]
    [InlineData("../mine")]
    [InlineData("polyterm")]
    [InlineData("")]
    public void ReadLicense_OfAnIDThatCantBeInstalled_IsNothing(string id)
    {
        _installed.HasLicense(id).Should().BeFalse();
        _installed.ReadLicense(id).Should().Be((null, null));
    }

    private ManageThemesWindow Open(Func<CancellationToken, Task<byte[]>>? download = null)
    {
        var window = new ManageThemesWindow(_manager, _installed, id => _manager.Apply(id, _manager.Appearance))
        {
            // The real one opens a dialog, which would wait for ever here.
            Confirm = (_, _, _) => Task.FromResult(true),
            ShowLicenseText = (title, text) =>
            {
                _shown.Add((title, text));
                return Task.CompletedTask;
            },
        };
        if (download is not null) window.Download = download;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static Button LicenceButton(ManageThemesWindow window, string id) =>
        window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && b.Content as string == "Licence"
                && b.DataContext is ThemeRow { Id: var rowId } && rowId == id
                || b.IsEffectivelyVisible && b.Content as string == "Licence" && b.DataContext is BrowseRow { Id: var browseId } && browseId == id);

    [AvaloniaFact]
    public async Task TheInstalledTab_HasALicenceButton_OnlyWhereThereIsAFile_AndItOpensTheText()
    {
        _installed.Install(Read(Mit));
        _installed.Install(Read(null, id: "bare"));
        _manager.Add(_installed.Load("mine")!);
        _manager.Add(_installed.Load("bare")!);
        var window = Open();

        window.GetVisualDescendants().OfType<Button>()
            .Where(b => b.IsEffectivelyVisible && b.Content as string == "Licence").Select(b => ((ThemeRow)b.DataContext!).Id)
            .Should().Equal("mine");

        var button = LicenceButton(window, "mine");
        button.GetValue(Avalonia.Automation.AutomationProperties.NameProperty).Should().Be("Licence of mine");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Yield();

        _shown.Should().Equal(("Licence of mine", Mit));
        window.Close();
    }

    [AvaloniaFact]
    public async Task ALicence_ThatCantBeShown_IsSaidInTheResultPanel_AndNothingOpens()
    {
        _installed.Install(Read(Mit));
        _manager.Add(_installed.Load("mine")!);
        File.WriteAllBytes(Path.Combine(Mine, "LICENSE.txt"), [0x4D, 0xFF]);
        var window = Open();

        await window.ShowLicenseAsync("mine", _installed.ReadLicense("mine"));

        _shown.Should().BeEmpty();
        window.FindControl<SelectableTextBlock>("ResultTitle")!.Text.Should().Contain("can't be shown");
        window.FindControl<SelectableTextBlock>("ResultDetails")!.Text.Should().Contain("UTF-8");
        window.Close();
    }

    [AvaloniaFact]
    public async Task TheLicence_ChangesWithAnUpdate_AndAnImportedThemeHasItAtOnce()
    {
        var window = Open();

        await window.ImportAsync(Zip(("theme.json", Text(Theme())), ("LICENSE.txt", Text(Mit))), "a.zip");
        Dispatcher.UIThread.RunJobs();
        LicenceButton(window, "mine").Should().NotBeNull();

        await window.ImportAsync(Zip(("theme.json", Text(Theme()))), "b.zip");
        Dispatcher.UIThread.RunJobs();
        window.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Content as string == "Licence")
            .Should().BeEmpty();
        window.Close();
    }

    [AvaloniaFact]
    public async Task TheBrowseTab_HasALicenceButton_BeforeInstalling_FromTheRepositorysCopy()
    {
        byte[] Repository()
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, text) in new[]
                {
                    ("themes/mine/theme.json", Theme()), ("themes/mine/LICENSE.txt", Mit),
                    ("themes/bare/theme.json", Theme("bare")),
                    ("themes/broken/theme.json", Theme("broken")), ("themes/broken/LICENSE.txt", "\u001b"),
                })
                {
                    using var entry = archive.CreateEntry("Repo-main/" + path).Open();
                    entry.Write(Text(text));
                }
            }
            return stream.ToArray();
        }

        var window = Open(_ => Task.FromResult(Repository()));
        await window.BrowseAsync();
        // Selecting the tab after the download has been listed, so that it doesn't download again.
        window.FindControl<TabControl>("Tabs")!.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();

        var rows = window.FindControl<ListBox>("BrowseList")!.Items.Cast<BrowseRow>().ToList();
        rows.Where(r => r.HasLicense).Select(r => r.Id).Should().Equal("mine");
        _installed.Contains("mine").Should().BeFalse();

        LicenceButton(window, "mine").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Task.Yield();
        _shown.Should().Equal(("Licence of mine", Mit));
        window.Close();
    }
}
