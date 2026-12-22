using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Updates;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The update window, the first-launch question, and when each comes up (issue #687). No test uses the network.</summary>
public sealed class UpdateWindowTests
{
    private const string Notes = "## Highlights in v1.5.0\n### Vaults\n- **New:** a [guide](https://example.com/guide)\n## What's Changed\n* x";

    private static readonly string[] s_buttons = ["DownloadButton", "SkipButton", "CloseButton"];

    private readonly AppSettings _settings = new();
    private int _requests;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Release(string version, string notes = Notes, string platform = "osx-arm64") =>
        JsonSerializer.Serialize(new
        {
            tag_name = "v" + version,
            body = notes,
            assets = new[] { new { name = $"PolyTerm-{version}-{platform}.dmg", state = "uploaded" } },
        });

    private UpdateChecker Checker(string answer, bool automatic = true, PackageInstall? package = null, Task? wait = null) =>
        new(_settings, () => { }, ReleaseVersion.Parse("1.4.0"), "osx-arm64", automatic, package, () => DateTimeOffset.UtcNow,
            NullLogger<UpdateChecker>.Instance, new Handler(async cancel =>
            {
                _requests++;
                if (wait is not null) await wait.WaitAsync(cancel);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) };
            }));

    private static T Find<T>(Window window, string name) where T : Control => window.FindControl<T>(name)!;
    private static string? Headline(Window window) => Find<TextBlock>(window, "HeadlineLabel").Text;
    private static string? Detail(Window window) => Find<TextBlock>(window, "DetailLabel").Text;
    private static void Click(Window window, string button) => Find<Button>(window, button).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static string[] ButtonsShown(Window window) =>
        s_buttons.Where(name => Find<Button>(window, name).IsVisible).ToArray();

    /// <summary>Lets the window work until <paramref name="done"/>, and fails if it never is.</summary>
    private static async Task Until(Func<bool> done)
    {
        var started = Stopwatch.StartNew();
        while (!done() && started.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10, Cancel);
        }
        done().Should().BeTrue("it should have happened within 5 seconds");
    }

    private static async Task<UpdateWindow> Checked(UpdateChecker checker)
    {
        var window = new UpdateWindow(checker);
        window.Show();
        await Until(() => !Find<ProgressBar>(window, "Progress").IsVisible);
        return window;
    }

    [AvaloniaFact]
    public async Task ANewVersion_IsShown_WithItsHighlightsAndLinks()
    {
        var window = await Checked(Checker(Release("1.5.0")));

        Headline(window).Should().Be("PolyTerm 1.5.0 is available");
        Detail(window).Should().Be("You have version 1.4.0.");
        ButtonsShown(window).Should().Equal("DownloadButton", "SkipButton", "CloseButton");
        Find<HyperlinkButton>(window, "NotesLink").NavigateUri!.AbsoluteUri
            .Should().Be("https://github.com/pipedream-studios/PolyTerm/releases/tag/v1.5.0");

        var highlights = Find<StackPanel>(window, "Highlights");
        highlights.GetVisualDescendants().OfType<HyperlinkButton>().Single().NavigateUri!.AbsoluteUri.Should().Be("https://example.com/guide");
        highlights.GetVisualDescendants().OfType<TextBlock>().Select(ControlAutomationPeer.CreatePeerForElement).Select(p => p.GetName())
            .Should().Contain(["Vaults", "New: a guide"], "a screen reader reads the text, not the pieces it's made of");
    }

    [AvaloniaFact]
    public async Task TheResult_MakesTheWindowGrowAroundItsCentre()
    {
        var answer = new TaskCompletionSource();
        var window = new UpdateWindow(Checker(Release("1.5.0"), wait: answer.Task));
        window.Styles.Add(new FluentTheme()); // Without a theme, a window doesn't fit its height to what's in it.
        window.Show();
        await Until(() => _requests == 1);
        window.Position = new PixelPoint(100, 400);
        Dispatcher.UIThread.RunJobs(); // Its first layout, which gives it its height.
        double Centre() => window.Position.Y + window.Bounds.Height * window.DesktopScaling / 2;
        var (height, centre) = (window.Bounds.Height, Centre());

        answer.SetResult();
        await Until(() => window.Bounds.Height > height);

        Centre().Should().BeApproximately(centre, 1);
    }

    [AvaloniaFact]
    public async Task WithoutHighlights_ThereIsStillTheLinkToTheNotes()
    {
        var window = await Checked(Checker(Release("1.5.0", notes: "")));

        Find<ScrollViewer>(window, "HighlightsScroller").IsVisible.Should().BeFalse();
        Find<HyperlinkButton>(window, "NotesLink").IsVisible.Should().BeTrue();
    }

    [AvaloniaFact]
    public async Task UpToDate_IsSaid()
    {
        var window = await Checked(Checker(Release("1.4.0")));

        Headline(window).Should().Be("PolyTerm is up to date");
        Detail(window).Should().Be("You have version 1.4.0.");
        ButtonsShown(window).Should().Equal("CloseButton");
        Find<HyperlinkButton>(window, "NotesLink").IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task AFailedCheck_SaysWhy()
    {
        var window = await Checked(Checker("not a release"));

        Headline(window).Should().Be("PolyTerm couldn't check for updates");
        Detail(window).Should().Contain("GitHub's answer can't be used");
        ButtonsShown(window).Should().Equal("CloseButton");
    }

    [AvaloniaFact]
    public async Task AVersionWithNoFileForThisComputer_OffersNoDownload()
    {
        var window = await Checked(Checker(Release("1.5.0", platform: "linux-x64")));

        Headline(window).Should().Be("PolyTerm 1.5.0 is out, but not for this computer");
        ButtonsShown(window).Should().Equal("CloseButton");
    }

    [AvaloniaFact]
    public async Task AVersionForAPackage_SaysToUseThePackageManager()
    {
        var window = await Checked(Checker(Release("1.5.0"), package: new PackageInstall("AUR")));

        Detail(window).Should().Be("You have version 1.4.0. PolyTerm was installed by a package manager (AUR). Use that to update it.");
        ButtonsShown(window).Should().Equal("CloseButton");
    }

    [AvaloniaFact]
    public async Task ClosingTheWindow_CancelsTheCheck()
    {
        var never = new TaskCompletionSource();
        var window = new UpdateWindow(Checker(Release("1.5.0"), wait: never.Task));
        window.Show();
        await Until(() => _requests == 1);
        Headline(window).Should().Be("Checking for updates…");

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => !window.IsVisible);

        Headline(window).Should().Be("Checking for updates…");
        _settings.LastUpdateCheck.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task SkipThisVersion_IsRemembered()
    {
        var window = await Checked(Checker(Release("1.5.0")));

        Click(window, "SkipButton");

        window.IsVisible.Should().BeFalse();
        _settings.SkippedUpdateVersion.Should().Be("1.5.0");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDownloadPage_ClosesTheWindow_OnlyIfItOpened(bool opens)
    {
        var window = await Checked(Checker(Release("1.5.0")));
        Uri? opened = null;
        window.OpenPage = page =>
        {
            opened = page;
            return Task.FromResult(opens);
        };

        Click(window, "DownloadButton");
        Dispatcher.UIThread.RunJobs();

        opened!.AbsoluteUri.Should().Be("https://github.com/pipedream-studios/PolyTerm/releases/tag/v1.5.0");
        window.IsVisible.Should().Be(!opens);
        if (!opens) Detail(window).Should().Contain(opened.AbsoluteUri);
    }

    // The first launch, and the check at start-up.

    private static MainWindow ShowMain()
    {
        var main = new MainWindow();
        main.Show();
        return main;
    }

    private static T? Open<T>(MainWindow main) where T : Window => main.OwnedWindows.OfType<T>().SingleOrDefault(w => w.IsVisible);

    [AvaloniaFact]
    public async Task FirstLaunch_Asks_AndYesChecksRightAway()
    {
        var main = ShowMain();
        var start = main.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        await Until(() => Open<UpdateQuestionDialog>(main) is not null);
        _requests.Should().Be(0, "nothing is sent until the user has said yes");

        Click(Open<UpdateQuestionDialog>(main)!, "YesButton");
        await Until(() => Open<UpdateWindow>(main) is not null);
        await start;

        _settings.CheckForUpdates.Should().BeTrue();
        Headline(Open<UpdateWindow>(main)!).Should().Be("PolyTerm 1.5.0 is available");
        Open<UpdateWindow>(main)!.ShowActivated.Should().BeFalse("someone may be typing in a session");
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstLaunch_NoOrJustClosingIt_IsNo_AndItIsNotAskedAgain(bool button)
    {
        var main = ShowMain();
        var checker = Checker(Release("1.5.0"));
        var start = main.CheckForUpdatesAtStartUpAsync(checker, Cancel, TimeSpan.Zero);
        await Until(() => Open<UpdateQuestionDialog>(main) is not null);

        if (button) Click(Open<UpdateQuestionDialog>(main)!, "NoButton");
        else Open<UpdateQuestionDialog>(main)!.Close();
        await start;

        _settings.CheckForUpdates.Should().BeFalse();
        checker.ShouldAsk.Should().BeFalse();
        _requests.Should().Be(0);
    }

    [AvaloniaTheory]
    [InlineData(false, null)]
    [InlineData(true, "AUR")]
    public async Task WhenItCannotCheckByItself_ItDoesNotAsk(bool automatic, string? package)
    {
        var main = ShowMain();

        await main.CheckForUpdatesAtStartUpAsync(
            Checker(Release("1.5.0"), automatic, package is null ? null : new PackageInstall(package)), Cancel, TimeSpan.Zero);

        main.OwnedWindows.Should().BeEmpty();
        _settings.CheckForUpdates.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task AFoundUpdate_WaitsForAnOpenDialog()
    {
        _settings.CheckForUpdates = true;
        var main = ShowMain();
        var dialog = new ConfirmDialog();
        _ = dialog.ShowDialog(main);

        var start = main.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        await Until(() => _settings.LastUpdateCheck is not null);
        Dispatcher.UIThread.RunJobs();
        Open<UpdateWindow>(main).Should().BeNull();

        dialog.Close();
        await start;
        Open<UpdateWindow>(main).Should().NotBeNull();
    }

    private sealed class Handler(Func<CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(cancellationToken);
    }
}
