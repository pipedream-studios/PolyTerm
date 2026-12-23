using System.Diagnostics;
using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Installing an update on macOS (issue #692). Most of these need macOS's own tools, and only run there.</summary>
public sealed class MacUpdateInstallerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("polyterm-macos-update-tests-").FullName;
    /// <summary>A name with what a shell or AppleScript would trip over if it took it for anything but a name.</summary>
    private readonly string _folder;

    public MacUpdateInstallerTests()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS");
        _folder = Path.Combine(_root, "Poly \"1\" $x 'ë' \\ & co");
        Fill(_folder, "old");
    }

    public void Dispose() => Updater.DeleteFolder(_root);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Started => Path.Combine(_root, "started.txt");
    private string Download => Path.Combine(_root, "download");
    private string Work => Path.Combine(_root, ".work");

    /// <summary>A script stands in for PolyTerm, and writes down how it was started.</summary>
    private void Fill(string folder, string version)
    {
        Write(Path.Combine(folder, "PolyTerm"), $"#!/bin/sh\necho \"{version} [$*]\" > '{Started}.tmp'; mv '{Started}.tmp' '{Started}'\n");
        if (OperatingSystem.IsMacOS()) File.SetUnixFileMode(Path.Combine(folder, "PolyTerm"), (UnixFileMode)0b111_101_101);
        Write(Path.Combine(folder, "mcp", "polyterm-mcp"), version);
        Write(Path.Combine(folder, "MANIFEST.txt"), "PolyTerm\nmcp/polyterm-mcp\n");
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
    }

    private static VerifiedUpdate Update(string file) => new(ReleaseVersion.Parse("1.5.0")!, file);

    private MacUpdateInstaller Portable() => new(_folder + "/");

    private string App()
    {
        var app = Path.Combine(_root, "Apps", "PolyTerm.app");
        Fill(Path.Combine(app, "Contents", "MacOS"), "old");
        return app;
    }

    [Fact]
    public void TheApp_IsUpdatedFromTheDiskImage()
    {
        var installer = new MacUpdateInstaller(App() + "/Contents/MacOS/");

        installer.FileExtension.Should().Be(".dmg");
        installer.Obstacle.Should().BeNull();
        installer.Notice.Should().Contain("keychain").And.NotContain("administrator");
    }

    [Theory]
    [InlineData("Apps")]
    [InlineData("Apps/PolyTerm.app")]
    [InlineData("Apps/PolyTerm.app/Contents/MacOS")]
    public void AnAppThisUserCantReplace_NeedsAnAdministrator(string locked)
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Unix file permissions");
        var installer = new MacUpdateInstaller(App() + "/Contents/MacOS/");

        Locked(Path.Combine(_root, locked), () =>
        {
            installer.Obstacle.Should().BeNull();
            installer.Notice.Should().Contain("administrator's password");
        });
    }

    [Fact]
    public void APortableFolderThatCantBeReplaced_IsLeftAlone()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Unix file permissions");

        Locked(_root, () => Portable().Obstacle.Should().Contain("can't change the folder it's in"));
    }

    private static void Locked(string folder, Action act)
    {
        if (OperatingSystem.IsWindows()) return; // for the platform analyzer
        var before = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { act(); }
        finally { File.SetUnixFileMode(folder, before); }
    }

    [Fact]
    public void APortableFolder_IsUpdatedFromTheTarball()
    {
        // The Finder leaves these behind, and they're no one's work.
        Write(Path.Combine(_folder, "mcp", ".DS_Store"), "");

        Portable().FileExtension.Should().Be(".tar.gz");
        Portable().Obstacle.Should().BeNull();
    }

    [Fact]
    public void APortableFolderWithOtherFilesInIt_IsLeftAlone()
    {
        Write(Path.Combine(_folder, "mine", "notes.txt"), "");

        Portable().Obstacle.Should().Contain("mine/notes.txt");
    }

    [Fact]
    public void ACopyWithNoManifest_IsLeftAlone()
    {
        File.Delete(Path.Combine(_folder, "MANIFEST.txt"));

        Portable().Obstacle.Should().Contain("didn't come from a PolyTerm download");
    }

    [Fact]
    public void ALinkedFolder_IsLeftAlone()
    {
        var link = Path.Combine(_root, "current");
        Directory.CreateSymbolicLink(link, _folder);

        new MacUpdateInstaller(link).Obstacle.Should().Contain("ordinary folder of its own");
    }

    [Fact]
    public void AnAppMacOSRunsFromATemporaryCopy_IsLeftAlone() =>
        new MacUpdateInstaller("/private/var/folders/x/T/AppTranslocation/1234/d/PolyTerm.app/Contents/MacOS/")
            .Obstacle.Should().Contain("read-only place");

    [Fact]
    public async Task AnUpdateThatCantBeUnpacked_LeavesNothingBehind()
    {
        var tarball = Path.Combine(Download, "PolyTerm.tar.gz");
        Write(tarball, "not a tarball");

        await FluentActions.Awaiting(() => Portable().StartAsync(Update(tarball), Cancel)).Should().ThrowAsync<UpdateException>();

        Directory.EnumerateDirectories(_root).Should().BeEquivalentTo([_folder, Download]);
    }

    [Fact]
    public async Task TheDiskImagesApp_IsOnlyTakenWithAWholeSignature()
    {
        var app = Path.Combine(_root, "image", "PolyTerm.app");
        Write(Path.Combine(app, "Contents", "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
            <key>CFBundleIdentifier</key><string>com.polyterm.PolyTerm</string>
            <key>CFBundleExecutable</key><string>PolyTerm</string>
            </dict></plist>
            """);
        Write(Path.Combine(app, "Contents", "Resources", "file.txt"), "signed");
        Directory.CreateDirectory(Path.Combine(app, "Contents", "MacOS"));
        File.Copy("/usr/bin/true", Path.Combine(app, "Contents", "MacOS", "PolyTerm"));
        Run("/usr/bin/codesign", "--force", "--sign", "-", app);
        var image = Path.Combine(Download, "PolyTerm.dmg");
        Directory.CreateDirectory(Download);

        Run("/usr/bin/hdiutil", "create", "-quiet", "-volname", "PolyTerm test", "-srcfolder", Path.Combine(_root, "image"), "-fs", "HFS+", image);
        await MacUpdateInstaller.CopyAppAsync(image, Path.Combine(_root, "good"), Cancel);
        File.ReadAllText(Path.Combine(_root, "good", "Contents", "Resources", "file.txt")).Should().Be("signed");
        Directory.EnumerateFileSystemEntries(Path.Combine(Download, "mount")).Should().BeEmpty("the image is closed again");

        Write(Path.Combine(_root, "good", "Contents", "Resources", "file.txt"), "changed");
        (await FluentActions.Awaiting(() => MacUpdateInstaller.CheckSignatureAsync(Path.Combine(_root, "good"), Cancel))
            .Should().ThrowAsync<UpdateException>()).WithMessage("*signature isn't valid*");
    }

    // The script.

    /// <summary>The same AppleScript, without the password.</summary>
    private static readonly string s_ask = MacUpdateInstaller.AskForAdministrator.Replace(" with administrator privileges", "");

    /// <summary>Runs the script while a stand-in for the old PolyTerm closes, and gives how the new one was started.</summary>
    private async Task<string> RunAsync(string staged = "")
    {
        Write(Path.Combine(Download, "PolyTerm.tar.gz"), "");
        using var old = Process.Start(new ProcessStartInfo("/bin/cat") { RedirectStandardInput = true })!;
        await MacUpdateInstaller.StartHelperAsync(_folder, Work, staged, Download, old.Id, s_ask, Cancel);
        File.ReadAllText(Path.Combine(_folder, "mcp", "polyterm-mcp")).Should().Be("old", "nothing changes until PolyTerm has closed");
        old.StandardInput.Close();

        var waited = Stopwatch.StartNew();
        while (!File.Exists(Started) && waited.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50, Cancel);
        Directory.EnumerateDirectories(_root).Should().Equal([_folder], "the download and the other version are deleted");
        return File.ReadAllText(Started).Trim();
    }

    [Fact]
    public async Task ThePortableFolder_IsSwapped()
    {
        Fill(Path.Combine(Work, "new"), "new");

        (await RunAsync()).Should().Be("new []");

        File.ReadAllText(Path.Combine(_folder, "mcp", "polyterm-mcp")).Should().Be("new");
    }

    [Fact]
    public async Task ASwapThatFailsHalfway_PutsTheOldVersionBack()
    {
        Directory.CreateDirectory(Work); // with no new version in it

        (await RunAsync()).Should().Be("old [--update-failed=failed]");

        File.ReadAllText(Path.Combine(_folder, "mcp", "polyterm-mcp")).Should().Be("old");
    }

    [Fact]
    public async Task AsAnAdministrator_TheNewVersionIsCopiedFromTheDownload()
    {
        var staged = Path.Combine(Download, "new");
        Fill(staged, "new");

        (await RunAsync(staged)).Should().Be("new []");
    }

    [Theory]
    [InlineData("error number -128", "*administrator's permission*")]
    [InlineData("error \"no\" number 1", "*couldn't be put beside*")]
    public async Task WithoutAnAdministratorsPassword_NothingIsStarted(string ask, string message)
    {
        Directory.CreateDirectory(Download);

        (await FluentActions.Awaiting(() => MacUpdateInstaller.StartHelperAsync(
                _folder, Work, Path.Combine(Download, "new"), Download, Environment.ProcessId, ask, Cancel))
            .Should().ThrowAsync<UpdateException>()).WithMessage(message);

        Directory.EnumerateDirectories(_root).Should().BeEquivalentTo([_folder, Download]);
    }
}
