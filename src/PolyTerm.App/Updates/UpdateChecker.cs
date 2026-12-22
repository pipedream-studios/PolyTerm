using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Updates;

/// <summary>What a check for updates found.</summary>
internal abstract record UpdateCheckResult
{
    private UpdateCheckResult() { }

    /// <summary>There's no newer version.</summary>
    public sealed record UpToDate : UpdateCheckResult;

    /// <summary>There's a newer version, with a file for this platform.</summary>
    public sealed record Available(LatestRelease Release) : UpdateCheckResult;

    /// <summary>There's a newer version, but it has no file for this platform.</summary>
    public sealed record NotForThisPlatform(LatestRelease Release) : UpdateCheckResult;

    /// <summary>The check didn't work. The message is for the user.</summary>
    public sealed record Failed(string Message) : UpdateCheckResult;
}

/// <summary>
/// Asks GitHub whether there's a newer PolyTerm (issue #685). The request says nothing about the user or the machine,
/// not even which version is running: the comparing is done here.
/// </summary>
/// <remarks>Use it from the UI thread, which is where the settings are changed.</remarks>
/// <param name="save">Saves <paramref name="settings"/>.</param>
/// <param name="running">The version that's running, or null when the build has none, and then nothing is newer.</param>
/// <param name="platform">See <see cref="LatestRelease.RunningPlatform"/>.</param>
/// <param name="automaticChecksPossible">See <see cref="CanCheckAutomatically"/>.</param>
/// <param name="package">The package this PolyTerm is from, or null. One from a package only checks when it's asked to.</param>
/// <param name="handler">What sends the request, or null for the network. Tests pass one.</param>
internal sealed class UpdateChecker(
    AppSettings settings, Action save, ReleaseVersion? running, string platform, bool automaticChecksPossible,
    PackageInstall? package, Func<DateTimeOffset> now, ILogger<UpdateChecker> logger, HttpMessageHandler? handler = null)
{
    /// <summary>Set to <c>1</c> or <c>true</c>, it turns off automatic checks and the question about them, for managed machines.</summary>
    public const string NoCheckVariable = "POLYTERM_NO_UPDATE_CHECK";

    public const string LatestReleaseUrl = "https://api.github.com/repos/pipedream-studios/PolyTerm/releases/latest";

    /// <summary>The least time between automatic checks.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>How long after start-up the automatic check waits, so that it doesn't slow it down.</summary>
    public static readonly TimeSpan StartUpDelay = TimeSpan.FromSeconds(10);

    // An answer is about 20 kB. It has the release notes in it.
    private const long MaxBytes = 1024 * 1024;

    /// <summary>
    /// Whether this PolyTerm may check by itself at all. Not in a development build, nor with a data folder of its
    /// own, which is what the UI tests run with, nor where <see cref="NoCheckVariable"/> says not to.
    /// </summary>
    public static bool CanCheckAutomatically(bool developmentBuild, string? dataDirectory, string? noCheck) =>
        !developmentBuild && string.IsNullOrEmpty(dataDirectory) && !AppLogFilters.IsOptedIn(noCheck);

    /// <summary>The package this PolyTerm is from, or null. With one, show its advice and don't offer to update.</summary>
    public PackageInstall? Package => package;

    /// <summary>The version that's running, or null when the build has none.</summary>
    public ReleaseVersion? Running => running;

    /// <summary>Whether PolyTerm can check by itself, if the user lets it.</summary>
    public bool AutomaticChecksPossible => automaticChecksPossible && package is null;

    /// <summary>Whether to ask the user if PolyTerm may check by itself: once, and only if the answer would matter.</summary>
    public bool ShouldAsk => AutomaticChecksPossible && settings.CheckForUpdates is null;

    /// <summary>Whether the user lets PolyTerm check by itself. Setting it is their answer, so they aren't asked again.</summary>
    public bool ChecksAutomatically
    {
        get => settings.CheckForUpdates == true;
        set
        {
            settings.CheckForUpdates = value;
            save();
        }
    }

    /// <summary>Stops the check at start-up from mentioning <paramref name="release"/>. It will still mention a newer one.</summary>
    public void Skip(LatestRelease release)
    {
        settings.SkippedUpdateVersion = release.Version.ToString();
        save();
    }

    /// <summary>
    /// The check at start-up. It's only made if the user has said yes, and at most once in <see cref="Interval"/>.
    /// Anything that goes wrong is only logged.
    /// </summary>
    /// <returns>The newer version to tell the user about, or null for nothing, which includes one they chose to skip.</returns>
    /// <param name="delay">Null for <see cref="StartUpDelay"/>.</param>
    public async Task<LatestRelease?> CheckAtStartUpAsync(CancellationToken cancel, TimeSpan? delay = null)
    {
        if (package is not null)
            logger.LogInformation("PolyTerm doesn't check for updates by itself, because a package manager installed it ({Manager}).",
                package.Manager ?? "not named");
        try
        {
            if (!IsDue()) return null;
            await Task.Delay(delay ?? StartUpDelay, cancel);
            // They may have said no, or checked by hand, in the meantime.
            if (!IsDue()) return null;

            switch (await CheckAsync(cancel))
            {
                case UpdateCheckResult.Available { Release: var release }:
                    if (ReleaseVersion.Parse(settings.SkippedUpdateVersion) != release.Version) return release;
                    logger.LogInformation("PolyTerm {Version} is available, but the user chose to skip it.", release.Version);
                    return null;
                default:
                    return null;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
    }

    private bool IsDue()
    {
        if (!AutomaticChecksPossible || settings.CheckForUpdates != true) return false;
        // A time in the future is from before the clock was put right, and mustn't stop checks until it comes.
        return settings.LastUpdateCheck is not { } last || last > now() || now() - last >= Interval;
    }

    /// <summary>Checks now, whatever the settings say. This is what the user asking for a check runs.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> was cancelled.</exception>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancel)
    {
        LatestRelease release;
        try
        {
            release = LatestRelease.Parse(
                await ThemeRepository.DownloadAsync(new Uri(LatestReleaseUrl), MaxBytes, cancel, handler));
        }
        catch (ThemeDownloadException ex)
        {
            logger.LogWarning("Checking for updates failed: {Reason}", ex.Message);
            // GitHub allows 60 requests an hour from an address, which everyone behind it shares.
            return new UpdateCheckResult.Failed(ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests
                ? "GitHub has had too many requests from your network. Try again in an hour."
                : ex.Message);
        }
        catch (InvalidDataException ex)
        {
            logger.LogWarning(ex, "Checking for updates failed: GitHub's answer can't be used.");
            return new UpdateCheckResult.Failed($"GitHub's answer can't be used: {ex.Message}.");
        }

        // Only a check that worked counts, so one made while offline is made again at the next start.
        settings.LastUpdateCheck = now();
        save();

        if (running is null || !release.Version.IsNewerThan(running))
        {
            logger.LogInformation("PolyTerm is up to date. The latest release is {Version}.", release.Version);
            return new UpdateCheckResult.UpToDate();
        }
        // A package isn't made for the same platforms as our own files.
        if (package is null && !release.IsFor(platform))
        {
            logger.LogInformation("PolyTerm {Version} is available, but not for {Platform}.", release.Version, platform);
            return new UpdateCheckResult.NotForThisPlatform(release);
        }
        logger.LogInformation("PolyTerm {Version} is available.", release.Version);
        return new UpdateCheckResult.Available(release);
    }
}
