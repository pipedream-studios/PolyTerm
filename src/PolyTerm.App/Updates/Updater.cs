using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using PolyTerm.App.Themes;

namespace PolyTerm.App.Updates;

/// <summary>How much of an update has been downloaded.</summary>
/// <param name="Total">Null when GitHub didn't say.</param>
internal readonly record struct DownloadProgress(long Done, long? Total);

/// <summary>An update couldn't be downloaded, or isn't what it should be. The message is for the user.</summary>
/// <param name="canTryAgain">False when a check failed, which trying again won't change.</param>
internal sealed class UpdateException(string message, bool canTryAgain, Exception? inner = null) : Exception(message, inner)
{
    public bool CanTryAgain => canTryAgain;
}

/// <summary>
/// Downloads an update, checks that it's really from us, and hands it to this platform's installer (issue #690).
/// </summary>
/// <param name="installer">Null where PolyTerm can't update itself.</param>
/// <param name="running">The version that's running, or null when the build has none.</param>
/// <param name="platform">See <see cref="LatestRelease.RunningPlatform"/>.</param>
/// <param name="keys">Whose signatures to trust: <see cref="SignedChecksums.TrustedKeys"/>, except in tests.</param>
/// <param name="handler">What sends the requests, or null for the network. Tests pass one.</param>
/// <param name="temporaryFolder">Where to make the private folder, or null for the system's place for them.</param>
internal sealed class Updater(
    IUpdateInstaller? installer, ReleaseVersion? running, string platform, IReadOnlyList<Ed25519PublicKeyParameters> keys,
    ILogger<Updater> logger, HttpMessageHandler? handler = null, string? temporaryFolder = null)
{
    private const string Downloads = "https://github.com/pipedream-studios/PolyTerm/releases/download";

    // The list is under 1 kB, and the packages are up to 170 MB.
    private const int MaxListBytes = 64 * 1024;
    private const long MaxPackageBytes = 512L * 1024 * 1024;

    /// <summary>For the package. A slow connection may need a good while, and one that stops is given up on much sooner.</summary>
    private static readonly TimeSpan s_packageTimeLimit = TimeSpan.FromHours(2);

    /// <summary>Whether PolyTerm can install <paramref name="release"/> itself. If not, offer its download page.</summary>
    public bool CanInstall(LatestRelease release) =>
        installer is { Obstacle: null } && release.FileNames.Contains(PackageName(release.Version, installer));

    /// <summary>Why this copy can't update itself, if there's something to tell the user.</summary>
    public string? Obstacle => installer?.Obstacle;

    /// <summary>What the user should know before choosing to update.</summary>
    public string? Notice => installer?.Notice;

    private string PackageName(ReleaseVersion version, IUpdateInstaller with) => $"PolyTerm-{version}-{platform}{with.FileExtension}";

    /// <summary>
    /// Downloads the package for this computer and checks it: the list of checksums is signed by us, it has this
    /// package for this version, the version is newer than the one running, and the package matches its checksum.
    /// Whatever goes wrong, nothing is left behind.
    /// </summary>
    /// <exception cref="UpdateException">It couldn't be downloaded, or failed a check.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancel"/> was cancelled.</exception>
    public async Task<VerifiedUpdate> DownloadAsync(
        LatestRelease release, IProgress<DownloadProgress>? progress, CancellationToken cancel)
    {
        if (installer is null) throw new InvalidOperationException("There's no installer for this platform.");
        string? folder = null;
        try
        {
            if (running is null || !release.Version.IsNewerThan(running))
                throw new InvalidDataException($"Version {release.Version} isn't newer than the one you have.");

            // The version comes from GitHub's answer, which isn't signed. The list is, and the version is part of the
            // names in it, so an old release can't be passed off as a new one.
            var name = PackageName(release.Version, installer);
            var list = await DownloadSmallAsync(release, SignedChecksums.FileName, cancel);
            var signature = await DownloadSmallAsync(release, SignedChecksums.SignatureFileName, cancel);
            var expected = SignedChecksums.Verify(list, signature, keys).HashOf(name)
                ?? throw new InvalidDataException($"The release's list of checksums doesn't have {name}.");

            // On macOS and Linux this makes a folder only the user can open. On Windows, their temporary folder already is one.
            folder = temporaryFolder is null
                ? Directory.CreateTempSubdirectory("polyterm-update-").FullName
                : Directory.CreateDirectory(Path.Combine(temporaryFolder, Path.GetRandomFileName())).FullName;
            var path = Path.Combine(folder, name);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await ThemeRepository.DownloadAsync(
                    Url(release, name), file, MaxPackageBytes, cancel, handler, timeLimit: s_packageTimeLimit, progress: progress);
            }

            // Read back from the disk, so that this is what will be installed.
            await using (var file = File.OpenRead(path))
            {
                var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancel));
                if (actual != expected) throw new InvalidDataException("The download doesn't match its signed checksum.");
            }

            logger.LogInformation("Downloaded and verified {File}.", name);
            var update = new VerifiedUpdate(release.Version, path);
            folder = null; // It's the caller's now.
            return update;
        }
        catch (InvalidDataException ex)
        {
            logger.LogError("The update to {Version} was refused: {Reason}", release.Version, ex.Message);
            throw new UpdateException($"{ex.Message} Nothing was installed.", canTryAgain: false, ex);
        }
        catch (Exception ex) when (ex is ThemeDownloadException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Downloading the update to {Version} failed.", release.Version);
            throw new UpdateException(ex.Message, canTryAgain: true, ex);
        }
        finally
        {
            if (folder is not null) DeleteFolder(folder);
        }
    }

    /// <summary>Hands <paramref name="update"/> to the installer. PolyTerm has to close once this returns.</summary>
    public Task InstallAsync(VerifiedUpdate update, CancellationToken cancel)
    {
        logger.LogInformation("Installing PolyTerm {Version}.", update.Version);
        return installer!.StartAsync(update, cancel);
    }

    private Task<byte[]> DownloadSmallAsync(LatestRelease release, string name, CancellationToken cancel) =>
        release.FileNames.Contains(name)
            ? ThemeRepository.DownloadAsync(Url(release, name), MaxListBytes, cancel, handler)
            : throw new InvalidDataException($"The release has no {name}, so PolyTerm can't check that it's genuine.");

    /// <summary>
    /// Made from the version and the name, so nothing in GitHub's answer can point it elsewhere. GitHub sends it on to
    /// where it keeps the files, and .NET doesn't follow it from <c>https</c> to anything less.
    /// </summary>
    private static Uri Url(LatestRelease release, string name) => new($"{Downloads}/v{release.Version}/{name}");

    /// <summary>Deletes a download's folder. One that can't be deleted is left to the system's own clearing up.</summary>
    internal static void DeleteFolder(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
