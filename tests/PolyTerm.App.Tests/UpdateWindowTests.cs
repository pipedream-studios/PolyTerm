using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.Security;
using PolyTerm.App.Updates;
using PolyTerm.App.Views;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>The update window, the first-launch question, and when each comes up (issue #687). No test uses the network.</summary>
public sealed class UpdateWindowTests
{
    private const string Notes = "## Highlights in v1.5.0\n### Vaults\n- **New:** a [guide](https://example.com/guide)\n## What's Changed\n* x";

    private static readonly string[] s_buttons = ["UpdateButton", "DownloadButton", "SkipButton", "CloseButton"];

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
            NullLogger<UpdateChecker>.Instance, new Handler(async (_, cancel) =>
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

    // Updating (issue #690).

    private static readonly byte[] s_package = [1, 2, 3];

    /// <summary>A window showing 1.5.0, whose installer and downloads are fakes.</summary>
    private UpdateWindow Updatable(
        Installer installer, Func<int>? sessions = null, Action? quit = null, Func<string, byte[]?>? file = null, Task? wait = null,
        PackageInstall? package = null)
    {
        var key = new Ed25519PrivateKeyParameters(new SecureRandom());
        var list = Encoding.UTF8.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(s_package))}  PolyTerm-1.5.0-osx-arm64.dmg\n");
        var signature = new byte[Ed25519PrivateKeyParameters.SignatureSize];
        key.Sign(Ed25519.Algorithm.Ed25519, null, list, 0, list.Length, signature, 0);
        var updater = new Updater(installer, ReleaseVersion.Parse("1.4.0"), "osx-arm64", [key.GeneratePublicKey()],
            NullLogger<Updater>.Instance, new Handler(async (request, cancel) =>
            {
                _requests++;
                if (wait is not null) await wait.WaitAsync(cancel);
                var name = request.RequestUri!.Segments[^1];
                var data = file?.Invoke(name) ?? name switch { "SHA256SUMS" => list, "SHA256SUMS.sig" => signature, _ => s_package };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            }));
        var release = new LatestRelease(ReleaseVersion.Parse("1.5.0")!, Notes, ["PolyTerm-1.5.0-osx-arm64.dmg", "SHA256SUMS", "SHA256SUMS.sig"]);
        var window = new UpdateWindow(Checker("", package: package), release, updater)
        {
            OpenSessions = sessions ?? (() => 0),
            Quit = quit ?? (() => { }),
        };
        window.Show();
        return window;
    }

    private static ConfirmDialog? Question(Window window) => window.OwnedWindows.OfType<ConfirmDialog>().SingleOrDefault(w => w.IsVisible);

    [AvaloniaFact]
    public async Task Update_DownloadsIt_StartsTheInstaller_AndClosesPolyTerm()
    {
        var installer = new Installer();
        var quits = 0;
        var window = Updatable(installer, quit: () => quits++);
        ButtonsShown(window).Should().Equal("UpdateButton", "SkipButton", "CloseButton");

        Click(window, "UpdateButton");
        await Until(() => quits > 0);

        quits.Should().Be(1);
        installer.Started!.Version.ToString().Should().Be("1.5.0");
        window.Close();
        File.Exists(installer.Started.FilePath).Should().BeTrue("it's the installer's to delete now");
        installer.Started.Dispose();
    }

    [AvaloniaFact]
    public async Task WithSessionsOpen_ItAsksFirst_AndNoKeepsTheDownloadForLater()
    {
        var installer = new Installer();
        var quits = 0;
        var window = Updatable(installer, sessions: () => 2, quit: () => quits++);

        Click(window, "UpdateButton");
        await Until(() => Question(window) is not null);
        Find<TextBlock>(Question(window)!, "MessageLabel").Text.Should().Contain("2 open sessions will be disconnected");
        Question(window)!.Close(false);
        await Until(() => Find<Button>(window, "UpdateButton").IsVisible);

        installer.Started.Should().BeNull();
        quits.Should().Be(0);
        Headline(window).Should().Be("PolyTerm 1.5.0 is ready to install");
        var requests = _requests;

        Click(window, "UpdateButton");
        await Until(() => Question(window) is not null);
        Question(window)!.Close(true);
        await Until(() => quits > 0);

        _requests.Should().Be(requests, "it was already downloaded");
        installer.Started!.Dispose();
    }

    [AvaloniaFact]
    public async Task AnUpdateThatFailsACheck_IsNotInstalled_AndOffersNothingMore()
    {
        var installer = new Installer();
        var window = Updatable(installer, file: name => name.EndsWith(".dmg", StringComparison.Ordinal) ? [9] : null);

        Click(window, "UpdateButton");
        await Until(() => Headline(window) == "PolyTerm couldn't be updated");

        Detail(window).Should().Be("The download doesn't match its signed checksum. Nothing was installed.");
        ButtonsShown(window).Should().Equal("CloseButton");
        installer.Started.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task AnInstallerThatCantStart_SaysWhy_AndPolyTermStaysOpen()
    {
        var quits = 0;
        var window = Updatable(new Installer { Failure = new IOException("The disk is full.") }, quit: () => quits++);

        Click(window, "UpdateButton");
        await Until(() => Headline(window) == "PolyTerm couldn't be updated");

        Detail(window).Should().Be("The disk is full.");
        ButtonsShown(window).Should().Equal("UpdateButton", "DownloadButton", "CloseButton");
        Find<Button>(window, "CloseButton").IsEnabled.Should().BeTrue();
        quits.Should().Be(0);
        window.Close();
        window.IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task Escape_CancelsTheDownload()
    {
        var never = new TaskCompletionSource();
        var installer = new Installer();
        var window = Updatable(installer, wait: never.Task);

        Click(window, "UpdateButton");
        await Until(() => _requests == 1);
        Headline(window).Should().Be("Downloading PolyTerm 1.5.0…");
        ButtonsShown(window).Should().Equal("CloseButton");

        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        await Until(() => !window.IsVisible);
        installer.Started.Should().BeNull();
    }

    [AvaloniaFact]
    public async Task TheWindowCantBeClosed_WhileTheInstallerIsStarting()
    {
        var ready = new TaskCompletionSource();
        var quits = 0;
        var installer = new Installer { Wait = ready.Task };
        var window = Updatable(installer, quit: () => quits++);

        Click(window, "UpdateButton");
        await Until(() => installer.Started is not null);
        window.Close();
        window.IsVisible.Should().BeTrue();
        File.Exists(installer.Started!.FilePath).Should().BeTrue();

        ready.SetResult();
        await Until(() => quits > 0);
        window.Close();
        window.IsVisible.Should().BeFalse();
        installer.Started.Dispose();
    }

    [AvaloniaFact]
    public void WhereItCantUpdateItself_ItSaysWhy_AndOffersTheDownloadPage()
    {
        var window = Updatable(new Installer { Obstacle = "PolyTerm's folder can't be written to." });

        Detail(window).Should().Be("You have version 1.4.0. PolyTerm's folder can't be written to.");
        ButtonsShown(window).Should().Equal("DownloadButton", "SkipButton", "CloseButton");
    }

    [AvaloniaFact]
    public void WhatAnUpdateWillClose_IsSaidBeforeItsChosen()
    {
        var window = Updatable(new Installer { Notice = "AI tools will be disconnected." });

        Detail(window).Should().Be("You have version 1.4.0. AI tools will be disconnected.");
        ButtonsShown(window).Should().Equal("UpdateButton", "SkipButton", "CloseButton");
    }

    [AvaloniaFact]
    public async Task AnUpdateThatWasntInstalled_IsSaidAtTheNextStart_BeforeAnythingElse()
    {
        var main = ShowMain();
        var start = main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero, "It was in use.");
        await Until(() => Open<UpdateWindow>(main) is not null);

        var window = Open<UpdateWindow>(main)!;
        Headline(window).Should().Be("PolyTerm wasn't updated");
        Detail(window).Should().StartWith("It was in use. ");
        ButtonsShown(window).Should().Equal("CloseButton");
        Find<ProgressBar>(window, "Progress").IsVisible.Should().BeFalse();
        Open<UpdateQuestionDialog>(main).Should().BeNull();

        window.Close();
        await Until(() => Open<UpdateQuestionDialog>(main) is not null);
        Open<UpdateQuestionDialog>(main)!.Close();
        await start;
    }

    [AvaloniaFact]
    public void APackage_IsNeverUpdatedFromHere()
    {
        ButtonsShown(Updatable(new Installer(), package: new PackageInstall("AUR"))).Should().Equal("CloseButton");
    }

    private sealed class Installer : IUpdateInstaller
    {
        public string FileExtension => ".dmg";
        public string? Obstacle { get; init; }
        public string? Notice { get; init; }
        public Exception? Failure { get; init; }
        public Task? Wait { get; init; }
        public VerifiedUpdate? Started { get; private set; }

        public async Task StartAsync(VerifiedUpdate update, CancellationToken cancel)
        {
            if (Failure is not null) throw Failure;
            Started = update;
            if (Wait is not null) await Wait;
        }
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
        var start = main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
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
        var start = main.Updates.CheckForUpdatesAtStartUpAsync(checker, Cancel, TimeSpan.Zero);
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

        await main.Updates.CheckForUpdatesAtStartUpAsync(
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

        var start = main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        await Until(() => _settings.LastUpdateCheck is not null);
        Dispatcher.UIThread.RunJobs();
        Open<UpdateWindow>(main).Should().BeNull();

        dialog.Close();
        await start;
        Open<UpdateWindow>(main).Should().NotBeNull();
    }

    // While PolyTerm is open (issue #843).

    /// <summary>Has a day pass, with GitHub giving <paramref name="answer"/>, and lets the window show what's found.</summary>
    private async Task ADayLater(MainWindow main, string answer)
    {
        _settings.CheckForUpdates = true;
        _settings.LastUpdateCheck = null;
        using var quit = new CancellationTokenSource();
        var looks = 0;
        await main.Updates.KeepCheckingForUpdatesAsync(Checker(answer), quit.Token, (_, cancel) =>
        {
            if (looks++ == 1) quit.Cancel();
            return Task.Delay(0, cancel);
        });
        Dispatcher.UIThread.RunJobs();
    }

    private static string? Notice(MainWindow main) =>
        Find<Button>(main, "UpdateNotice") is { IsVisible: true } notice ? (string?)notice.Content : null;

    [AvaloniaFact]
    public async Task AnUpdateFoundWhileOpen_IsANotice_WhichOpensTheWindow()
    {
        var main = ShowMain();
        var typing = new TextBox();
        Find<DockPanel>(main, "StatusItems").Children.Insert(0, typing);
        typing.Focus();

        await ADayLater(main, Release("1.5.0"));

        Notice(main).Should().Be("PolyTerm 1.5.0 is available");
        main.OwnedWindows.Should().BeEmpty();
        typing.IsFocused.Should().BeTrue();

        Click(main, "UpdateNotice");
        await Until(() => Open<UpdateWindow>(main) is not null);
        Headline(Open<UpdateWindow>(main)!).Should().Be("PolyTerm 1.5.0 is available");
        Notice(main).Should().BeNull();
        _requests.Should().Be(1, "it shows what was found");
    }

    [AvaloniaFact]
    public async Task AVersion_IsMentionedOnce_AndANewerOneReplacesIt()
    {
        var main = ShowMain();
        await ADayLater(main, Release("1.5.0"));
        await ADayLater(main, Release("1.5.1"));
        Notice(main).Should().Be("PolyTerm 1.5.1 is available");

        Click(main, "UpdateNotice");
        await Until(() => Open<UpdateWindow>(main) is not null);
        Open<UpdateWindow>(main)!.Close();
        await ADayLater(main, Release("1.5.1"));
        Notice(main).Should().BeNull();

        await ADayLater(main, Release("1.5.2"));
        Notice(main).Should().Be("PolyTerm 1.5.2 is available");
    }

    [AvaloniaFact]
    public async Task AVersionShownAtStartUp_IsNotMentionedAgain()
    {
        _settings.CheckForUpdates = true;
        var main = ShowMain();
        await main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        Open<UpdateWindow>(main)!.Close();

        await ADayLater(main, Release("1.5.0"));

        Notice(main).Should().BeNull();
    }

    [AvaloniaFact]
    public async Task CheckingByHand_TakesTheNoticeAway_OnceItHasShownThatVersion()
    {
        var main = ShowMain();
        await ADayLater(main, Release("1.5.0"));

        await CheckByHand("not a release");
        Notice(main).Should().NotBeNull("that check failed, so it showed nothing");

        await CheckByHand(Release("1.5.0"));
        Notice(main).Should().BeNull();

        async Task CheckByHand(string answer)
        {
            var window = new UpdateWindow(Checker(answer));
            var shown = main.Updates.ShowUpdateWindowAsync(window);
            await Until(() => !Find<ProgressBar>(window, "Progress").IsVisible);
            window.Close();
            await shown;
        }
    }

    [AvaloniaFact]
    public async Task AtStartUp_WithASessionOpen_ItIsANotice()
    {
        _settings.CheckForUpdates = true;
        var main = ShowMain();
        main.Quitting.OpenSessions = () => 1;

        await main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);

        main.OwnedWindows.Should().BeEmpty();
        Notice(main).Should().Be("PolyTerm 1.5.0 is available");
    }

    [AvaloniaFact]
    public async Task TheNotice_LeavesAnOpenUpdateWindowAlone()
    {
        _settings.CheckForUpdates = true;
        var main = ShowMain();
        await main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        var window = Open<UpdateWindow>(main);
        await ADayLater(main, Release("1.5.1"));

        Click(main, "UpdateNotice");
        Dispatcher.UIThread.RunJobs();

        Open<UpdateWindow>(main).Should().BeSameAs(window, "it may be downloading");
        Notice(main).Should().Be("PolyTerm 1.5.1 is available");
    }

    // In the app's whole window, with its menu and its sessions.

    private const string AutomaticChecks = "action.help.automaticUpdateChecks";

    private MainWindowHost Host(bool automatic = true) =>
        new(s => s.AddSingleton(Checker(Release("1.5.0"), automatic)));

    [AvaloniaFact]
    public void AutomaticChecks_AreSwitchedOnAndOffInTheMenu()
    {
        using var host = Host();
        var item = host.Item(AutomaticChecks);
        (item.IsVisible, item.IsChecked).Should().Be((true, false));

        host.Choose(AutomaticChecks);
        (item.IsChecked, _settings.CheckForUpdates).Should().Be((true, true));
        host.Choose(AutomaticChecks);
        (item.IsChecked, _settings.CheckForUpdates).Should().Be((false, false));
    }

    [AvaloniaFact]
    public void WhereItCannotCheckByItself_TheMenuHasNoSwitch()
    {
        using var host = Host(automatic: false);
        host.Item(AutomaticChecks).IsVisible.Should().BeFalse();
    }

    [AvaloniaFact]
    public async Task StartingUp_SaysWhatFailed_ThenAsks_AndQuittingStopsTheCheck()
    {
        using var host = Host();
        var main = host.Window;
        using var quit = new CancellationTokenSource();
        main.Updates.StartUpdateChecks(Checker(Release("1.5.0")), "It was in use.", quit.Token);
        Headline(Open<UpdateWindow>(main)!).Should().Be("PolyTerm wasn't updated");
        Open<UpdateWindow>(main)!.Close();
        await Until(() => Open<UpdateQuestionDialog>(main) is not null);

        Click(Open<UpdateQuestionDialog>(main)!, "YesButton");
        host.Settle();
        host.Item(AutomaticChecks).IsChecked.Should().BeTrue("the menu shows the answer");
        quit.Cancel();
        host.Settle();

        _requests.Should().Be(0, "the check waits a while after the start");
        host.Vm.ConnectionError.Should().BeNull("quitting isn't a failure");
    }

    [AvaloniaFact]
    public async Task QuittingWhileAFoundUpdateWaitsForADialog_StopsIt()
    {
        _settings.CheckForUpdates = true;
        var main = ShowMain();
        var dialog = new ConfirmDialog();
        _ = dialog.ShowDialog(main);
        using var quit = new CancellationTokenSource();
        var start = main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), quit.Token, TimeSpan.Zero);
        await Until(() => _settings.LastUpdateCheck is not null);
        Dispatcher.UIThread.RunJobs();

        quit.Cancel();
        await FluentActions.Awaiting(() => start).Should().ThrowAsync<OperationCanceledException>();
        Open<UpdateWindow>(main).Should().BeNull();
    }

    [AvaloniaFact]
    public async Task HelpCheckForUpdates_Checks_UnlessAFoundUpdateIsOpen()
    {
        _settings.CheckForUpdates = true;
        using var host = Host();
        var main = host.Window;
        await main.Updates.CheckForUpdatesAtStartUpAsync(Checker(Release("1.5.0")), Cancel, TimeSpan.Zero);
        var found = Open<UpdateWindow>(main);

        host.Choose("action.help.checkForUpdates");
        Open<UpdateWindow>(main).Should().BeSameAs(found);
        _requests.Should().Be(1);

        found!.Close();
        host.Choose("action.help.checkForUpdates");
        await Until(() => _requests == 2);
        await Until(() => Headline(Open<UpdateWindow>(main)!) == "PolyTerm 1.5.0 is available");
        Open<UpdateWindow>(main)!.IsDialog.Should().BeTrue();
        Open<UpdateWindow>(main)!.Close();
    }

    [AvaloniaFact]
    public async Task TheWindowFromTheNotice_KnowsTheSessions_GivesTheKeyboardBack_AndQuitsWithoutAskingAgain()
    {
        using var host = Host();
        var main = host.Window;
        var terminal = host.OpenTerminal();
        await ADayLater(main, Release("1.5.0"));
        Find<Button>(main, "UpdateNotice").Focus();

        Click(main, "UpdateNotice");
        await Until(() => Open<UpdateWindow>(main) is not null);
        var window = Open<UpdateWindow>(main)!;
        window.OpenSessions().Should().Be(1);
        window.Close();
        host.Settle();
        main.KeyTextInput("1");
        terminal.Got.ToString().Should().Be("1");

        window.Quit();
        // Shutdown raises Closing even though it can't be stopped.
        QuitQuestionTests.CloseFor(main, WindowCloseReason.ApplicationShutdown, force: true);
        Dispatcher.UIThread.RunJobs();
        Open<ConfirmDialog>(main).Should().BeNull();
        main.IsVisible.Should().BeFalse();
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            answer(request, cancellationToken);
    }
}
