using System.IO.Compression;
using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Icons;
using PolyTerm.App.Themes;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The Browse tab of Manage Themes, and the download behind it (issue #564). Nothing here uses the network.</summary>
public sealed class BrowseThemesTests : IDisposable
{
    private const string Icons = """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "paths": ["M1 1h2"] } } }""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "polyterm-browse-" + Guid.NewGuid().ToString("N"));
    private readonly ListLogger _logger = new();
    private readonly ThemeManager _manager;
    private readonly InstalledThemes _installed;
    private readonly List<string> _asked = [];
    private bool _answer = true;
    private int _downloads;

    public BrowseThemesTests()
    {
        var app = ThemeTestHost.FluentApp();
        var baseColors = ThemeBase.FromApplication(app);
        _installed = new InstalledThemes(_root, baseColors, _logger);
        _manager = new ThemeManager(app, BuiltInThemes.Load(baseColors, _logger), () => true);
    }

    public void Dispose()
    {
        // The test app is shared: leave it with the stock Fluent and the default theme.
        _manager.Apply(BuiltInThemes.DefaultId, ThemeManager.FollowSystem);
        IconLibrary.Use(null);
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static string Theme(string id, string icons = "classic", string chrome = "#202040") =>
        ThemeTestHost.Theme(dark: $$""" "colors": { "Fluent.ChromeBackground": "{{chrome}}" } """, id: id, icons: icons);

    /// <summary>A zip laid out as GitHub's, with the paths given from the repository's top folder.</summary>
    private static byte[] Repository(params (string Path, string Text)[] files) =>
        Repository([.. files.Select(file => (file.Path, Encoding.UTF8.GetBytes(file.Text)))]);

    /// <summary>The same, for files that aren't text, such as images.</summary>
    private static byte[] Repository((string Path, byte[] Bytes)[] files)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            archive.CreateEntry("PolyTerm-Themes-main/");
            foreach (var (path, bytes) in files)
            {
                using var entry = archive.CreateEntry("PolyTerm-Themes-main/" + path).Open();
                entry.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    private ManageThemesWindow Open(Func<CancellationToken, Task<byte[]>> download)
    {
        var window = new ManageThemesWindow(_manager, _installed, id => _manager.Apply(id, _manager.Appearance))
        {
            Confirm = (title, _, _) =>
            {
                _asked.Add(title);
                return Task.FromResult(_answer);
            },
            Download = cancel =>
            {
                _downloads++;
                return download(cancel);
            },
        };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private ManageThemesWindow OpenBrowse(byte[] zip)
    {
        var window = Open(_ => Task.FromResult(zip));
        SelectTab(window, 1);
        return window;
    }

    private static void SelectTab(ManageThemesWindow window, int index)
    {
        window.FindControl<TabControl>("Tabs")!.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
    }

    private static List<BrowseRow> Rows(ManageThemesWindow window) =>
        [.. window.FindControl<ListBox>("BrowseList")!.Items.Cast<BrowseRow>()];

    private static bool Shows(ManageThemesWindow window, string control) => window.FindControl<Control>(control)!.IsVisible;

    /// <summary>What the row offers, as its buttons say it.</summary>
    private static string Offers(BrowseRow row) => string.Join(", ", new[]
    {
        row.CanUpdate ? "Update" : null, row.CanInstall ? "Install" : null, row.CanUse ? "Use" : null, row.InUse ? "In use" : null,
    }.OfType<string>());

    [AvaloniaFact]
    public void OnlyOpeningTheTab_Downloads_AndOnlyOnce()
    {
        var window = Open(_ => Task.FromResult(Repository(("themes/a/theme.json", Theme("a")))));
        window.FindControl<ListBox>("ThemeList")!.SelectedIndex = 1;
        Dispatcher.UIThread.RunJobs();
        _downloads.Should().Be(0);

        SelectTab(window, 1);
        Rows(window).Should().ContainSingle();
        window.FindControl<ListBox>("BrowseList")!.SelectedIndex = 0;
        SelectTab(window, 0);
        SelectTab(window, 1);

        _downloads.Should().Be(1);
        window.Close();
    }

    [AvaloniaFact]
    public void TheList_HasTheUsableThemesByName_AndSaysHowManyWereLeftOut()
    {
        var window = OpenBrowse(Repository(
            ("README.md", "x"), ("theme.json", Theme("top")), ("other/c/theme.json", Theme("c")),
            ("themes/b/theme.json", Theme("b")), ("themes/a/theme.json", Theme("a")),
            ("themes/broken/theme.json", "{"), ("themes/renamed/theme.json", Theme("a")), ("themes/polyterm/theme.json", Theme("polyterm")),
            ("themes/newer/theme.json", Theme("newer").Replace("\"formatVersion\": 1", "\"formatVersion\": 2"))));

        Rows(window).Select(r => r.Id).Should().Equal("a", "b");
        Shows(window, "BrowseList").Should().BeTrue();
        Shows(window, "LeftOutText").Should().BeTrue();
        window.FindControl<TextBlock>("LeftOutText")!.Text.Should().StartWith("4 themes aren't listed");
        _logger.Warnings.Should().Contain(m => m.Contains("renamed") && m.Contains("folder's name"));
        Directory.Exists(_root).Should().BeFalse("nothing is stored by browsing");
        window.Close();
    }

    [AvaloniaFact]
    public async Task Installing_DoesntSwitch_AndTheRowFollowsWhatIsInstalled()
    {
        var window = OpenBrowse(Repository(("themes/a/theme.json", Theme("a", "./icons.json")), ("themes/a/icons.json", Icons)));
        var row = Rows(window).Single();
        Shows(window, "LeftOutText").Should().BeFalse();
        Offers(row).Should().Be("Install");

        await window.InstallAsync(row);
        Offers(row).Should().Be("Use");
        _manager.Current.Id.Should().Be(BuiltInThemes.DefaultId);
        _asked.Should().BeEmpty();
        _installed.Load().Should().ContainSingle().Which.Icons!.Id.Should().Be("own");
        window.FindControl<TabControl>("Tabs")!.SelectedIndex.Should().Be(1);

        _manager.Apply("a", ThemeManager.Dark);
        Offers(row).Should().Be("In use");

        await window.RemoveAsync(window.FindControl<ListBox>("ThemeList")!.Items.Cast<ThemeRow>().Single(r => r.Id == "a"));
        Offers(row).Should().Be("Install");
        window.Close();
    }

    [AvaloniaFact]
    public async Task AnInstalledThemeThatDiffers_IsOfferedAnUpdate_WhichAsksFirst()
    {
        var old = _installed.ReadRepository(Repository(("themes/a/theme.json", Theme("a", chrome: "#402020")))).Single();
        _installed.Install(old);
        _manager.Add(old.Theme!);
        _manager.Apply("a", ThemeManager.Dark);
        var window = OpenBrowse(Repository(("themes/a/theme.json", Theme("a"))));
        var row = Rows(window).Single();
        Offers(row).Should().Be("Update, In use");

        _answer = false;
        await window.InstallAsync(row);
        _asked.Should().Equal("Update Theme");
        _installed.Matches(old).Should().BeTrue();

        _answer = true;
        await window.InstallAsync(row);
        _installed.Matches(row.Package).Should().BeTrue();
        _manager.Current.Should().BeSameAs(row.Theme, "the theme in use shows its new colours at once");
        Offers(row).Should().Be("In use");
        window.Close();
    }

    private const string ImageIcons = """{ "formatVersion": 1, "id": "own", "icons": { "tree.folder": { "image": "icons/folder.png" } } }""";

    /// <summary>The start of a PNG file, which is all the loader reads, then 8 bytes of <paramref name="fill"/>.</summary>
    private static byte[] Png(byte fill)
    {
        var bytes = new byte[41];
        byte[] start = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 16, 0, 0, 0, 16];
        start.CopyTo(bytes, 0);
        Array.Fill(bytes, fill, 33, 8);
        return bytes;
    }

    private static byte[] WithImage(byte fill) => Repository(
        [("themes/a/theme.json", Encoding.UTF8.GetBytes(Theme("a", "./icons.json"))),
         ("themes/a/icons.json", Encoding.UTF8.GetBytes(ImageIcons)), ("themes/a/icons/folder.png", Png(fill))]);

    [AvaloniaFact]
    public async Task ATheme_WhereOnlyAnImageChanged_IsOfferedAnUpdate_ThatReplacesTheImageAtOnce()
    {
        var old = _installed.ReadRepository(WithImage(1)).Single();
        old.Problems.Should().BeEmpty();
        _installed.Install(old);
        _manager.Add(old.Theme!);
        var window = OpenBrowse(WithImage(2));
        var row = Rows(window).Single();
        Offers(row).Should().Be("Update, Use");
        _installed.Matches(old).Should().BeTrue();

        await window.InstallAsync(row);

        _asked.Should().Equal("Update Theme");
        File.ReadAllBytes(Path.Combine(_root, "a", "icons", "folder.png")).Should().Equal(Png(2));
        Offers(row).Should().Be("Use");
        _installed.Load().Should().ContainSingle().Which.Icons!.Icons["tree.folder"].Image!.Dark.Name.Should().Be("icons/folder.png");
        _manager.Find("a").Should().BeSameAs(row.Theme);

        await window.RemoveAsync(window.FindControl<ListBox>("ThemeList")!.Items.Cast<ThemeRow>().Single(r => r.Id == "a"));
        Directory.Exists(Path.Combine(_root, "a")).Should().BeFalse("no theme folder or icons folder is left");
        window.Close();
    }

    [AvaloniaFact]
    public void FilesPutThereByHand_AreOnlyUsableOnceInstalled()
    {
        var zip = Repository(("themes/a/theme.json", Theme("a")));
        _installed.Install(_installed.ReadRepository(zip).Single());

        var window = OpenBrowse(zip);

        Offers(Rows(window).Single()).Should().Be("Install");
        window.Close();
    }

    [AvaloniaFact]
    public void Matching_LooksAtTheIconsToo()
    {
        var plain = _installed.ReadRepository(Repository(("themes/a/theme.json", Theme("a")))).Single();
        var own = _installed.ReadRepository(Repository(("themes/a/theme.json", Theme("a", "./icons.json")), ("themes/a/icons.json", Icons))).Single();
        _installed.Matches(plain).Should().BeFalse("nothing is installed");

        _installed.Install(own);
        _installed.Matches(own).Should().BeTrue();
        File.WriteAllText(Path.Combine(_root, "a", "icons.json"), Icons.Replace("M1 1h2", "M1 1h3"));
        _installed.Matches(own).Should().BeFalse();

        _installed.Install(plain);
        _installed.Matches(plain).Should().BeTrue();
        File.WriteAllText(Path.Combine(_root, "a", "icons.json"), Icons);
        _installed.Matches(plain).Should().BeFalse();
    }

    [AvaloniaFact]
    public void AFailedDownload_SaysWhy_AndTryAgainWorks()
    {
        Func<byte[]> answer = () => throw new ThemeDownloadException("GitHub couldn't be reached.");
        var window = Open(_ => Task.FromResult(answer()));
        SelectTab(window, 1);
        Shows(window, "FailedPanel").Should().BeTrue();
        window.FindControl<SelectableTextBlock>("FailedText")!.Text.Should().Be("GitHub couldn't be reached.");

        // Coming back to the tab doesn't contact GitHub again by itself.
        SelectTab(window, 0);
        SelectTab(window, 1);
        _downloads.Should().Be(1);

        void TryAgain()
        {
            window.FindControl<Button>("TryAgainButton")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
        }

        answer = () => "<html>"u8.ToArray();
        TryAgain();
        window.FindControl<SelectableTextBlock>("FailedText")!.Text.Should().Contain("isn't a zip file");
        answer = () => Repository(("README.md", "x"));
        TryAgain();
        window.FindControl<SelectableTextBlock>("FailedText")!.Text.Should().Contain("no themes");
        answer = () => Repository(("themes/a/theme.json", Theme("a")));
        TryAgain();
        Shows(window, "FailedPanel").Should().BeFalse();
        Rows(window).Should().ContainSingle();
        window.Close();
    }

    [AvaloniaFact]
    public void ClosingTheWindow_StopsTheDownload()
    {
        CancellationToken token = default;
        var window = Open(async cancel =>
        {
            token = cancel;
            await Task.Delay(Timeout.Infinite, cancel);
            return [];
        });
        SelectTab(window, 1);
        Shows(window, "LoadingPanel").Should().BeTrue();

        window.Close();
        Dispatcher.UIThread.RunJobs();

        token.IsCancellationRequested.Should().BeTrue();
        Shows(window, "FailedPanel").Should().BeFalse();
    }

    [AvaloniaFact]
    public void ThePreview_HasAStripForEachVariant_WithTheBasesColoursWhereTheThemeHasNone()
    {
        var json = ThemeTestHost.Theme(
            dark: """ "colors": { "Fluent.WindowBackground": "#201030", "Fluent.ChromeBackground": "#80000000", "Fluent.Accent": "#9A4FC0" } """,
            light: "", id: "a");
        var window = OpenBrowse(Repository(("themes/a/theme.json", json)));
        var previews = Rows(window).Single().Previews;

        previews.Select(p => p.Label).Should().Equal("Dark", "Light");
        var dark = previews[0].Colours.Cast<ISolidColorBrush>().Select(b => b.Color).ToList();
        dark[0].Should().Be(Color.Parse("#201030"));
        dark[1].Should().Be(ColorContrast.Over(Color.Parse("#80000000"), dark[0]));
        dark[3].Should().Be(Color.Parse("#9A4FC0"));
        previews[1].Colours.Cast<ISolidColorBrush>().First().Color.Should().Be(_installed.BaseColors.Window(dark: false));
        previews.SelectMany(p => p.Colours).Cast<ISolidColorBrush>().Should().OnlyContain(b => b.Color.A == 255);
        window.Close();
    }

    [AvaloniaFact]
    public void ThePreview_BlendsASeeThroughWindowColourOnce()
    {
        var json = ThemeTestHost.Theme(light: """ "colors": { "Fluent.WindowBackground": "#80C0A0E0" } """, id: "a");
        var package = _installed.ReadRepository(Repository(("themes/a/theme.json", json))).Single();

        var light = new BrowseRow(package, package.Theme!, _installed.BaseColors, _ => true).Previews.Single();

        light.Colours.Cast<ISolidColorBrush>().First().Color.Should()
            .Be(ColorContrast.Over(Color.Parse("#80C0A0E0"), _installed.BaseColors.Window(dark: false)));
    }

    [AvaloniaFact]
    public async Task TheDownload_ReturnsWhatGitHubSends()
    {
        HttpRequestMessage? sent = null;
        var bytes = await ThemeRepository.DownloadAsync(CancellationToken.None, new Handler((request, _) =>
        {
            sent = request;
            return Answer(new ByteArrayContent([1, 2, 3]));
        }));

        bytes.Should().Equal(1, 2, 3);
        sent!.RequestUri!.AbsoluteUri.Should().Be(ThemeRepository.ZipUrl);
        sent.Headers.UserAgent.ToString().Should().Be("PolyTerm");
    }

    [AvaloniaFact]
    public async Task TheDownload_SaysWhyItFailed()
    {
        async Task Fails(string reason, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send,
            TimeSpan? stall = null, TimeSpan? total = null)
        {
            var download = () => ThemeRepository.DownloadAsync(CancellationToken.None, new Handler(send), stall, total);
            (await download.Should().ThrowAsync<ThemeDownloadException>()).Which.Message.Should().Contain(reason);
        }

        await Fails("couldn't be reached", (_, _) => throw new HttpRequestException("No such host"));
        await Fails("(503)", (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        // The size is known at once, or it is only found out as the bytes come.
        await Fails("32 MiB", (_, _) => Answer(new ByteArrayContent(new byte[ThemeRepository.MaxZip + 1])));
        await Fails("32 MiB", (_, _) => Answer(new StreamContent(new Zeros())));
        await Fails("too long", async (_, cancel) =>
        {
            await Task.Delay(Timeout.Infinite, cancel);
            return new HttpResponseMessage();
        }, TimeSpan.FromMilliseconds(50));
        // The answer starts in time, but its body never ends.
        await Fails("too long", (_, _) => Answer(new StreamContent(new EndlessWait())), TimeSpan.FromMilliseconds(50));
    }

    [AvaloniaFact]
    public async Task ASlowDownload_FinishesWhileDataKeepsComing_ButNotForEver()
    {
        // 8 pieces, 40 ms apart: 320 ms in all, with the stall limit at 200 ms.
        byte[] zip = [1, 2, 3, 4, 5, 6, 7, 8];
        var slow = await ThemeRepository.DownloadAsync(CancellationToken.None,
            new Handler((_, _) => Answer(new StreamContent(new Trickle(zip, TimeSpan.FromMilliseconds(40))))),
            stallLimit: TimeSpan.FromMilliseconds(200));
        slow.Should().Equal(zip);

        var download = () => ThemeRepository.DownloadAsync(CancellationToken.None,
            new Handler((_, _) => Answer(new StreamContent(new Trickle(zip, TimeSpan.FromMilliseconds(40))))),
            stallLimit: TimeSpan.FromMilliseconds(200), timeLimit: TimeSpan.FromMilliseconds(100));
        (await download.Should().ThrowAsync<ThemeDownloadException>()).Which.Message.Should().Be("The download took too long.");
    }

    [AvaloniaFact]
    public async Task ACancelledDownload_IsntAFailure()
    {
        using var cancel = new CancellationTokenSource();
        var download = ThemeRepository.DownloadAsync(cancel.Token, new Handler(async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        }));
        await cancel.CancelAsync();

        await FluentActions.Awaiting(() => download).Should().ThrowAsync<OperationCanceledException>();
    }

    private static Task<HttpResponseMessage> Answer(HttpContent content) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    /// <summary>As many zero bytes as are asked for, for ever, and not seekable, so that the size isn't known until it is read.</summary>
    private sealed class Zeros : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { Array.Clear(buffer, offset, count); return count; }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>One byte at a time, with a wait before each.</summary>
    private sealed class Trickle(byte[] bytes, TimeSpan every) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(every, cancellationToken);
            return await base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        }
    }

    private sealed class EndlessWait : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
