using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Checking GitHub for a newer version (issue #685). No test uses the network.</summary>
public sealed class UpdateCheckerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);

    private readonly AppSettings _settings = new();
    private readonly List<HttpRequestMessage> _requests = [];
    private int _saves;
    private DateTimeOffset _now = Now;

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>GitHub's answer about a release, with the parts PolyTerm doesn't use left out.</summary>
    private static string Release(string tag, string? notes = "## Highlights", string state = "uploaded", params string[] files) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            body = notes,
            html_url = "https://example.com/elsewhere",
            assets = files.Select(name => new { name, state }),
        });

    private static string ReleaseForMac(string version) => Release("v" + version, files: $"PolyTerm-{version}-osx-arm64.dmg");

    private UpdateChecker Checker(string answer, HttpStatusCode status = HttpStatusCode.OK, bool automatic = true, string? running = "1.4.0") =>
        Checker(() => new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") }, automatic, running);

    private UpdateChecker Checker(
        Func<HttpResponseMessage> answer, bool automatic = true, string? running = "1.4.0", PackageInstall? package = null) =>
        new(_settings, () => _saves++, ReleaseVersion.Parse(running), "osx-arm64", automatic, package, () => _now,
            NullLogger<UpdateChecker>.Instance, new Handler(request =>
            {
                _requests.Add(request);
                return answer();
            }));

    private static Task<LatestRelease?> StartUp(UpdateChecker checker) => checker.CheckAtStartUpAsync(Cancel, TimeSpan.Zero);

    [Fact]
    public async Task ANewerRelease_IsFound_WithItsNotesAndItsOwnPage()
    {
        var result = await Checker(ReleaseForMac("1.5.0")).CheckAsync(Cancel);

        var release = result.Should().BeOfType<UpdateCheckResult.Available>().Which.Release;
        release.Version.ToString().Should().Be("1.5.0");
        release.Notes.Should().Be("## Highlights");
        release.PageUrl.Should().Be("https://github.com/pipedream-studios/PolyTerm/releases/tag/v1.5.0");
    }

    [Theory]
    [InlineData("1.4.0")]
    [InlineData("1.3.9")]
    public async Task TheSameOrAnOlderRelease_IsUpToDate(string latest)
    {
        (await Checker(ReleaseForMac(latest)).CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.UpToDate>();
    }

    [Fact]
    public async Task ABuildWithNoVersion_IsNeverToldToUpdate()
    {
        (await Checker(ReleaseForMac("1.5.0"), running: null).CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.UpToDate>();
    }

    [Theory]
    [InlineData("uploaded", "PolyTerm-1.5.0-osx-x64.dmg")]
    [InlineData("uploaded", "PolyTerm-1.4.0-osx-arm64.dmg")]
    [InlineData("starter", "PolyTerm-1.5.0-osx-arm64.dmg")]
    public async Task AReleaseWithNoFileForThisPlatform_IsNotOffered(string state, string file)
    {
        _settings.CheckForUpdates = true;
        var checker = Checker(Release("v1.5.0", state: state, files: file));

        (await checker.CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.NotForThisPlatform>();
        _settings.LastUpdateCheck = null;
        (await StartUp(checker)).Should().BeNull();
    }

    [Fact]
    public async Task TheRequest_SaysNothingAboutTheUserOrTheMachine()
    {
        await Checker(ReleaseForMac("1.5.0")).CheckAsync(Cancel);

        var request = _requests.Should().ContainSingle().Subject;
        request.RequestUri!.AbsoluteUri.Should().Be("https://api.github.com/repos/pipedream-studios/PolyTerm/releases/latest");
        request.Headers.Should().ContainSingle();
        request.Headers.UserAgent.ToString().Should().Be("PolyTerm");
    }

    [Fact]
    public async Task ItIsOnlyAutomatic_OnceTheUserHasSaidYes()
    {
        var checker = Checker(ReleaseForMac("1.5.0"));

        checker.ShouldAsk.Should().BeTrue();
        (await StartUp(checker)).Should().BeNull();

        _settings.CheckForUpdates = false;
        checker.ShouldAsk.Should().BeFalse();
        (await StartUp(checker)).Should().BeNull();
        _requests.Should().BeEmpty();

        _settings.CheckForUpdates = true;
        checker.ShouldAsk.Should().BeFalse();
        (await StartUp(checker))!.Version.ToString().Should().Be("1.5.0");
    }

    [Fact]
    public async Task WhereAutomaticChecksArentPossible_OnlyAskingForOneWorks()
    {
        var checker = Checker(ReleaseForMac("1.5.0"), automatic: false);

        checker.ShouldAsk.Should().BeFalse();
        _settings.CheckForUpdates = true;
        (await StartUp(checker)).Should().BeNull();
        _requests.Should().BeEmpty();

        (await checker.CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.Available>();
    }

    [Fact]
    public async Task APackage_OnlyChecksWhenAskedTo_AndNeedsNoFileOfOurs()
    {
        var checker = Checker(
            () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Release("v1.5.0")) },
            package: new PackageInstall("AUR"));

        checker.AutomaticChecksPossible.Should().BeFalse();
        checker.ShouldAsk.Should().BeFalse();
        _settings.CheckForUpdates = true; // Such as from before, when it wasn't a package.
        (await StartUp(checker)).Should().BeNull();
        _requests.Should().BeEmpty();

        (await checker.CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.Available>()
            .Which.Release.Notes.Should().Be("## Highlights");
        checker.Package!.Advice.Should().Contain("AUR");
    }

    [Theory]
    [InlineData(false, null, null, true)]
    [InlineData(false, "", "0", true)]
    [InlineData(true, null, null, false)]
    [InlineData(false, "/tmp/data", null, false)]
    [InlineData(false, null, "1", false)]
    [InlineData(false, null, "TRUE", false)]
    public void AutomaticChecks_ArePossible(bool development, string? dataDirectory, string? noCheck, bool expected)
    {
        UpdateChecker.CanCheckAutomatically(development, dataDirectory, noCheck).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(-23.9, false)]
    [InlineData(-24.0, true)]
    [InlineData(1.0, true)] // The clock was wrong when it was saved.
    public async Task AutomaticChecks_AreADayApart(double? lastCheckHours, bool checks)
    {
        _settings.CheckForUpdates = true;
        _settings.LastUpdateCheck = lastCheckHours is { } hours ? Now.AddHours(hours) : null;

        await StartUp(Checker(ReleaseForMac("1.5.0")));

        _requests.Should().HaveCount(checks ? 1 : 0);
        _saves.Should().Be(checks ? 1 : 0);
        if (checks) _settings.LastUpdateCheck.Should().Be(Now);
    }

    [Fact]
    public async Task SayingNo_WhileTheStartUpCheckWaits_StopsIt()
    {
        _settings.CheckForUpdates = true;
        var check = Checker(ReleaseForMac("1.5.0")).CheckAtStartUpAsync(Cancel, TimeSpan.FromMilliseconds(200));
        _settings.CheckForUpdates = false;

        (await check).Should().BeNull();
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ASkippedVersion_IsOnlyShownWhenAskedFor_AndTheNextOneIsShown()
    {
        _settings.CheckForUpdates = true;
        _settings.SkippedUpdateVersion = "1.5.0";

        (await StartUp(Checker(ReleaseForMac("1.5.0")))).Should().BeNull();
        (await Checker(ReleaseForMac("1.5.0")).CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.Available>();

        _settings.LastUpdateCheck = null;
        (await StartUp(Checker(ReleaseForMac("1.5.1"))))!.Version.ToString().Should().Be("1.5.1");
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "", "too many requests")]
    [InlineData(HttpStatusCode.TooManyRequests, "", "too many requests")]
    [InlineData(HttpStatusCode.InternalServerError, "", "(500)")]
    [InlineData(HttpStatusCode.OK, "", "can't be used")]
    [InlineData(HttpStatusCode.OK, "<html>", "can't be used")]
    [InlineData(HttpStatusCode.OK, "[]", "can't be used")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"v1.5.0"}""", "can't be used")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":7,"assets":[]}""", "can't be used")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"v1.5.0","assets":[7]}""", "can't be used")]
    [InlineData(HttpStatusCode.OK, """{"tag_name":"../elsewhere","assets":[]}""", "isn't a version")]
    public async Task AFailedCheck_SaysWhy_AndIsSilentAtStartUp_AndDoesNotCount(HttpStatusCode status, string answer, string reason)
    {
        _settings.CheckForUpdates = true;
        var checker = Checker(answer, status);

        (await checker.CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.Failed>().Which.Message.Should().Contain(reason);
        (await StartUp(checker)).Should().BeNull();

        _requests.Should().HaveCount(2);
        _settings.LastUpdateCheck.Should().BeNull();
        _saves.Should().Be(0);
    }

    [Fact]
    public async Task BeingOffline_IsAFailedCheck()
    {
        var checker = Checker(() => throw new HttpRequestException("No such host"));

        (await checker.CheckAsync(Cancel)).Should().BeOfType<UpdateCheckResult.Failed>().Which.Message.Should().Contain("couldn't be reached");
    }

    [Fact]
    public async Task QuittingWhileTheStartUpCheckWaits_IsNotAFailure()
    {
        _settings.CheckForUpdates = true;
        using var quit = new CancellationTokenSource();
        var check = Checker(ReleaseForMac("1.5.0")).CheckAtStartUpAsync(quit.Token);
        await quit.CancelAsync();

        (await check).Should().BeNull();
        _requests.Should().BeEmpty();
    }

    // While PolyTerm is open (issue #843).

    /// <summary>
    /// Runs the checks made while PolyTerm is open through <paramref name="looks"/>, one for each time it looks
    /// whether one is due. Each sets the scene, such as moving the clock on.
    /// </summary>
    /// <returns>The versions it told the user about.</returns>
    private static async Task<List<string>> WhileOpen(UpdateChecker checker, params Action[] looks)
    {
        var found = new List<string>();
        using var quit = new CancellationTokenSource();
        var look = 0;
        await checker.KeepCheckingAsync(release => found.Add(release.Version.ToString()), quit.Token, (time, cancel) =>
        {
            time.Should().Be(UpdateChecker.LookEvery);
            if (look == looks.Length) quit.Cancel();
            else looks[look++]();
            return Task.Delay(0, cancel);
        });
        look.Should().Be(looks.Length);
        return found;
    }

    private Action After(double hours) => () => _now += TimeSpan.FromHours(hours);

    [Fact]
    public async Task WhileOpen_ACheckIsMade_WhenADayHasPassedSinceTheLast()
    {
        _settings.CheckForUpdates = true;
        _settings.LastUpdateCheck = Now;

        (await WhileOpen(Checker(ReleaseForMac("1.5.0")), After(12), After(11.9))).Should().BeEmpty();
        _requests.Should().BeEmpty();

        (await WhileOpen(Checker(ReleaseForMac("1.5.0")), After(0.1), After(0.2), After(23.7))).Should().Equal("1.5.0");
        _requests.Should().ContainSingle();
        (await WhileOpen(Checker(ReleaseForMac("1.5.0")), After(0.1))).Should().Equal("1.5.0");
    }

    [Fact]
    public async Task WhileOpen_ALongSleep_MakesOneCheck()
    {
        _settings.CheckForUpdates = true;
        _settings.LastUpdateCheck = Now;

        (await WhileOpen(Checker(ReleaseForMac("1.5.0")), After(24 * 5), After(0), After(0.2))).Should().Equal("1.5.0");
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task WhileOpen_AFailedCheck_IsMadeAgainAfterAnHour()
    {
        _settings.CheckForUpdates = true;
        var works = false;
        var checker = Checker(() => works
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ReleaseForMac("1.5.0")) }
            : throw new HttpRequestException("No such host"));

        (await StartUp(checker)).Should().BeNull();
        await WhileOpen(checker, After(0.2), After(0.7));
        _requests.Should().HaveCount(1, "an hour hasn't passed");

        await WhileOpen(checker, After(0.1), After(0.2));
        _requests.Should().HaveCount(2, "it failed again, and waits again");

        works = true;
        (await WhileOpen(checker, After(0.8), After(1))).Should().Equal("1.5.0");
        _requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task WhileOpen_AnUnexpectedError_DoesNotStopTheChecks()
    {
        _settings.CheckForUpdates = true;
        var checker = Checker(() => throw new InvalidOperationException("Unexpected"));

        await WhileOpen(checker, After(0), After(1), After(1));

        _requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task WhileOpen_TheSetting_CanBeSwitchedOnAndOff()
    {
        var checker = Checker(ReleaseForMac("1.5.0"));
        _settings.CheckForUpdates = false;

        await WhileOpen(checker, After(48));
        _requests.Should().BeEmpty();

        (await WhileOpen(checker, () => checker.ChecksAutomatically = true)).Should().Equal("1.5.0");

        await WhileOpen(checker, () =>
        {
            checker.ChecksAutomatically = false;
            _now += TimeSpan.FromHours(48);
        });
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task WhileOpen_ASkippedVersion_IsNotMentioned()
    {
        _settings.CheckForUpdates = true;
        _settings.SkippedUpdateVersion = "1.5.0";

        (await WhileOpen(Checker(ReleaseForMac("1.5.0")), After(0))).Should().BeEmpty();
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task WhereAutomaticChecksArentPossible_NoneAreMadeWhileOpen()
    {
        _settings.CheckForUpdates = true;

        await WhileOpen(Checker(ReleaseForMac("1.5.0"), automatic: false));

        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AReleaseWithNoNotes_HasEmptyOnes()
    {
        var result = await Checker(Release("v1.5.0", notes: null, files: "PolyTerm-1.5.0-osx-arm64.dmg")).CheckAsync(Cancel);

        result.Should().BeOfType<UpdateCheckResult.Available>().Which.Release.Notes.Should().BeEmpty();
    }

    [Fact]
    public void TheSettings_AreSaved_AndNotWrittenUntilThereIsAnAnswer()
    {
        JsonSerializer.Serialize(_settings).Should().NotContain("pdate");

        _settings.CheckForUpdates = false;
        _settings.SkippedUpdateVersion = "1.5.0";
        _settings.LastUpdateCheck = Now;
        var loaded = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_settings))!;

        loaded.CheckForUpdates.Should().BeFalse();
        loaded.SkippedUpdateVersion.Should().Be("1.5.0");
        loaded.LastUpdateCheck.Should().Be(Now);
    }

    [Fact]
    public void ThisBuild_HasAVersion_AndAPlatform()
    {
        ReleaseVersion.Running.Should().NotBeNull();
        LatestRelease.RunningPlatform.Should().MatchRegex("^(win|osx|linux)-(x64|arm64)$");
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
