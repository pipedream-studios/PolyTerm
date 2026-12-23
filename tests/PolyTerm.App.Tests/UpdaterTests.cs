using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Security;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Downloading an update and checking it (issue #690). No test uses the network.</summary>
public sealed class UpdaterTests : IDisposable
{
    private static readonly Ed25519PrivateKeyParameters s_main = new(new SecureRandom());
    private static readonly Ed25519PrivateKeyParameters s_spare = new(new SecureRandom());

    private const string Package = "PolyTerm-1.5.0-osx-arm64.dmg";
    private static readonly byte[] s_package = RandomNumberGenerator.GetBytes(300_000);

    private readonly string _temporary = Directory.CreateTempSubdirectory("polyterm-updater-tests-").FullName;
    private readonly List<Uri> _requests = [];
    /// <summary>What the release has, by name.</summary>
    private readonly Dictionary<string, Func<HttpContent>> _files = [];

    public UpdaterTests()
    {
        Add(Package, s_package);
        Sign($"{Hash(s_package)}  {Package}\n");
    }

    public void Dispose() => Directory.Delete(_temporary, recursive: true);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private void Add(string name, byte[] data) => _files[name] = () => new ByteArrayContent(data);

    private void Sign(string list, Ed25519PrivateKeyParameters? key = null)
    {
        var bytes = Encoding.UTF8.GetBytes(list);
        var signature = new byte[Ed25519PrivateKeyParameters.SignatureSize];
        (key ?? s_main).Sign(Ed25519.Algorithm.Ed25519, null, bytes, 0, bytes.Length, signature, 0);
        Add("SHA256SUMS", bytes);
        Add("SHA256SUMS.sig", signature);
    }

    private Updater Updater(string running = "1.4.0", IUpdateInstaller? installer = null) =>
        new(installer ?? new Installer(), ReleaseVersion.Parse(running), "osx-arm64",
            [s_main.GeneratePublicKey(), s_spare.GeneratePublicKey()], NullLogger<Updater>.Instance,
            new Handler(request =>
            {
                _requests.Add(request.RequestUri!);
                return _files.TryGetValue(request.RequestUri!.Segments[^1], out var content)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = content() }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }), _temporary);

    private LatestRelease Release(string version = "1.5.0") => new(ReleaseVersion.Parse(version)!, "", [.. _files.Keys]);

    private Task<VerifiedUpdate> Download(string version = "1.5.0", string running = "1.4.0", IProgress<DownloadProgress>? progress = null,
        CancellationToken? cancel = null) =>
        Updater(running).DownloadAsync(Release(version), progress, cancel ?? Cancel);

    private async Task<UpdateException> ShouldFail(Task download, string because)
    {
        var failure = (await FluentActions.Awaiting(() => download).Should().ThrowAsync<UpdateException>()).Which;
        failure.Message.Should().Contain(because);
        Directory.EnumerateFileSystemEntries(_temporary).Should().BeEmpty("nothing may be left behind");
        return failure;
    }

    private async Task ShouldBeRefused(Task download, string because) =>
        (await ShouldFail(download, because)).CanTryAgain.Should().BeFalse();

    [Fact]
    public async Task AGoodUpdate_IsDownloaded_FromThisRepositorysRelease_AndDeletedWhenDisposed()
    {
        var progress = new Reports();

        var update = await Download(progress: progress);

        update.Version.ToString().Should().Be("1.5.0");
        Path.GetFileName(update.FilePath).Should().Be(Package);
        (await File.ReadAllBytesAsync(update.FilePath, Cancel)).Should().Equal(s_package);
        const string release = "https://github.com/pipedream-studios/PolyTerm/releases/download/v1.5.0/";
        _requests.Select(r => r.AbsoluteUri).Should().Equal(release + "SHA256SUMS", release + "SHA256SUMS.sig", release + Package);
        progress.Should().BeInAscendingOrder(p => p.Done);
        progress[^1].Should().Be(new DownloadProgress(s_package.Length, s_package.Length));

        update.Dispose();
        Directory.EnumerateFileSystemEntries(_temporary).Should().BeEmpty();
    }

    [Fact]
    public async Task TheSpareKey_IsTrustedToo()
    {
        Sign($"{Hash(s_package)}  {Package}\n", s_spare);

        using var update = await Download();
        File.Exists(update.FilePath).Should().BeTrue();
    }

    [Fact]
    public async Task ASignatureByAnotherKey_IsRefused_BeforeThePackageIsDownloaded()
    {
        Sign($"{Hash(s_package)}  {Package}\n", new Ed25519PrivateKeyParameters(new SecureRandom()));

        await ShouldBeRefused(Download(), "isn't signed with a key PolyTerm trusts");
        _requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task AListChangedAfterSigning_IsRefused()
    {
        Add("SHA256SUMS", Encoding.UTF8.GetBytes($"{Hash([1])}  {Package}\n"));

        await ShouldBeRefused(Download(), "isn't signed with a key PolyTerm trusts");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(63)]
    [InlineData(65)]
    public async Task ASignatureOfTheWrongLength_IsRefused(int length)
    {
        Add("SHA256SUMS.sig", new byte[length]);

        await ShouldBeRefused(Download(), "isn't signed with a key PolyTerm trusts");
    }

    [Theory]
    [InlineData("SHA256SUMS")]
    [InlineData("SHA256SUMS.sig")]
    public async Task AReleaseThatIsntSigned_IsRefused(string missing)
    {
        _files.Remove(missing);

        await ShouldBeRefused(Download(), $"has no {missing}");
    }

    [Fact]
    public async Task APackageThatDoesntMatchItsChecksum_IsRefused()
    {
        var changed = s_package.ToArray();
        changed[1000] ^= 1;
        Add(Package, changed);

        await ShouldBeRefused(Download(), "doesn't match its signed checksum");
    }

    [Fact]
    public async Task APackageThatIsntInTheList_IsRefused()
    {
        Sign($"{Hash(s_package)}  PolyTerm-1.5.0-osx-x64.dmg\n");

        await ShouldBeRefused(Download(), $"doesn't have {Package}");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("not a checksum\n")]
    [InlineData("{0}  ../" + Package + "\n")]
    [InlineData("{0}  " + Package + "\n{0}  " + Package + "\n")]
    public async Task AListThatCantBeRead_IsRefused(string list)
    {
        Sign(string.Format(System.Globalization.CultureInfo.InvariantCulture, list, Hash(s_package)));

        await ShouldBeRefused(Download(), "can't be read");
    }

    [Fact]
    public async Task AnOldReleaseCalledANewOne_IsRefused()
    {
        // Everything 1.3.0 had, properly signed, under a newer release's tag.
        Sign($"{Hash(s_package)}  PolyTerm-1.3.0-osx-arm64.dmg\n");

        await ShouldBeRefused(Download(), $"doesn't have {Package}");
    }

    [Theory]
    [InlineData("1.5.0")]
    [InlineData("1.6.0")]
    public async Task AVersionThatIsntNewer_IsRefused(string running)
    {
        await ShouldBeRefused(Download(running: running), "isn't newer");
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task AnInterruptedDownload_LeavesNothing_AndCanBeTriedAgain()
    {
        _files[Package] = () => new StreamContent(new Interrupted(() => throw new IOException("The connection was reset.")));

        (await ShouldFail(Download(), "The connection was reset.")).CanTryAgain.Should().BeTrue();
    }

    [Fact]
    public async Task ACancelledDownload_LeavesNothing()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        _files[Package] = () => new StreamContent(new Interrupted(cancel.Cancel));

        await FluentActions.Awaiting(() => Download(cancel: cancel.Token)).Should().ThrowAsync<OperationCanceledException>();

        Directory.EnumerateFileSystemEntries(_temporary).Should().BeEmpty();
    }

    [Theory]
    [InlineData(".dmg", null, true)]
    [InlineData(".tar.gz", null, false)]
    [InlineData(".dmg", "It can't be written to.", false)]
    public void ItCanInstall_OnlyWithTheRightFileAndNothingInTheWay(string extension, string? obstacle, bool can)
    {
        Updater(installer: new Installer(extension, obstacle)).CanInstall(Release()).Should().Be(can);
    }

    [Fact]
    public void WithoutAnInstaller_ItCantInstall()
    {
        new Updater(null, ReleaseVersion.Parse("1.4.0"), "osx-arm64", [], NullLogger<Updater>.Instance)
            .CanInstall(Release()).Should().BeFalse();
    }

    [Fact]
    public void TheKeysBuiltIn_AreTheTwoInTheRepository()
    {
        SignedChecksums.TrustedKeys.Select(k => Convert.ToBase64String(k.GetEncoded())).Should().OnlyHaveUniqueItems().And.HaveCount(2);
    }

    [Fact]
    public void ASignatureMadeByOpenSsl_IsAccepted()
    {
        // Made with the command in sign-checksums.sh, and a key that was then thrown away.
        const string key = """
            -----BEGIN PUBLIC KEY-----
            MCowBQYDK2VwAyEAVZG0GrwEiNL73QRs01Y+tfXq8QrwtY9x0/XIhkMHHEc=
            -----END PUBLIC KEY-----
            """;
        const string signature = "8g1j8dGFH9KUVGrdsnNf+T0CkMCh7tM5T4ODLRueToShR9KGAFeyr6nCs3sRsv2f1W5eKPAk9BvKS5iFxeQcDw==";
        var hash = new string('0', 64);
        using var reader = new PemReader(new StringReader(key));

        var list = SignedChecksums.Verify(Encoding.UTF8.GetBytes($"{hash}  {Package}\n"), Convert.FromBase64String(signature),
            [(Ed25519PublicKeyParameters)reader.ReadObject()]);

        list.HashOf(Package).Should().Be(hash);
    }

    private sealed class Reports : List<DownloadProgress>, IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => Add(value);
    }

    private sealed class Installer(string extension = ".dmg", string? obstacle = null) : IUpdateInstaller
    {
        public string FileExtension => extension;
        public string? Obstacle => obstacle;
        public Task StartAsync(VerifiedUpdate update, CancellationToken cancel) => Task.CompletedTask;
    }

    /// <summary>Gives some data, then runs <paramref name="then"/> in place of the rest.</summary>
    private sealed class Interrupted(Action then) : MemoryStream(new byte[1000])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
            {
                then();
                cancellationToken.ThrowIfCancellationRequested();
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
