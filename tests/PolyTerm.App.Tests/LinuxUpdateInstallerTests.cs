using System.Diagnostics;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Installing an update on Linux (issue #693), with the real <c>install.sh</c>, which needs Linux's own tools.</summary>
public sealed class LinuxUpdateInstallerTests : IDisposable
{
    private const UnixFileMode Executable = (UnixFileMode)0b111_101_101;

    private readonly string _root = Directory.CreateTempSubdirectory("polyterm-linux-update-tests-").FullName;
    /// <summary>A name with what a shell would trip over if it took it for anything but a name.</summary>
    private readonly string _folder;

    public LinuxUpdateInstallerTests()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux");
        _folder = Path.Combine(_root, "opt", "Poly \"1\" $x 'ë' \\ & co=1");
    }

    public void Dispose() => Updater.DeleteFolder(_root);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private string Started => Path.Combine(_root, "started.txt");
    private string Download => Path.Combine(_root, "download");
    private string Work => Path.Combine(_root, "opt", ".work");
    private string Bin => Path.Combine(_root, "my bin");
    private string Data => Path.Combine(_root, "my data");
    private string Version => File.ReadAllText(Path.Combine(_folder, "mcp", "polyterm-mcp"));

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>An unpacked tarball. A script stands in for PolyTerm, and writes down how it was started.</summary>
    private void Unpack(string folder, string version, [CallerFilePath] string thisFile = "")
    {
        var files = new Dictionary<string, string>
        {
            ["PolyTerm"] = $"#!/bin/sh\necho \"{version} [$*]\" > '{Started}.tmp'; mv '{Started}.tmp' '{Started}'\n",
            ["cli/polyterm"] = version,
            ["mcp/polyterm-mcp"] = version,
            ["share/applications/polyterm.desktop"] = $"[Desktop Entry]\nComment={version}\nExec=polyterm-gui\n",
            ["share/icons/hicolor/256x256/apps/polyterm.png"] = version,
            ["install.sh"] = File.ReadAllText(
                Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", "packaging", "linux", "install.sh")).ReplaceLineEndings("\n"),
        };
        foreach (var (name, text) in files) Write(Path.Combine(folder, name), text);
        Write(Path.Combine(folder, "MANIFEST.txt"), string.Join('\n', files.Keys) + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(Path.Combine(folder, "PolyTerm"), Executable);
    }

    /// <summary>What the user did: unpacked the old version elsewhere, and ran its <c>install.sh</c> with folders of their own.</summary>
    private void Install()
    {
        var tarball = Path.Combine(_root, "unpacked");
        Unpack(tarball, "old");
        using var process = Process.Start(new ProcessStartInfo("bash",
            [Path.Combine(tarball, "install.sh"), "--install-dir", _folder, "--bin-dir", Bin, "--data-dir", Data])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var said = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, said);
        Directory.Delete(tarball, recursive: true);
    }

    private LinuxUpdateInstaller Installer() => new(_folder + "/");

    private static void Locked(string folder, Action act)
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "Unix file permissions");
        if (OperatingSystem.IsWindows()) return; // for the platform analyzer
        var before = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try { act(); }
        finally { File.SetUnixFileMode(folder, before); }
    }

    [Fact]
    public void AnUnpackedTarball_CanBeUpdated()
    {
        Unpack(_folder, "old");

        Installer().FileExtension.Should().Be(".tar.gz");
        Installer().Obstacle.Should().BeNull();
        InstallRecord.Read(_folder).Should().BeNull();
    }

    [Fact]
    public void AnInstalledCopy_CanBeUpdated_WithTheFoldersItWasInstalledWith()
    {
        Install();

        Installer().Obstacle.Should().BeNull();
        InstallRecord.Read(_folder)!.Arguments.Should().Equal("--install-dir", _folder, "--bin-dir", Bin, "--data-dir", Data);
    }

    [Fact]
    public void ARecord_CountsWhenItsFolderIsReachedThroughALink()
    {
        Unpack(_folder, "old");
        var link = Path.Combine(_root, "link");
        Directory.CreateSymbolicLink(link, Path.Combine(_root, "opt"));
        var installFolder = Path.Combine(link, Path.GetFileName(_folder));
        Write(Path.Combine(_folder, "install-record.txt"), $"# A comment\nformat=1\nsystem=1\ninstall-dir={installFolder}\nbin-dir=/b\ndata-dir=/d\n");

        InstallRecord.Read(_folder)!.Arguments.Should().Equal("--system", "--install-dir", installFolder, "--bin-dir", "/b", "--data-dir", "/d");
    }

    [Fact]
    public void ARecordFromAnotherFolder_DoesntCount()
    {
        Install();
        var moved = Path.Combine(_root, "moved");
        Directory.Move(_folder, moved);

        InstallRecord.Read(moved).Should().BeNull();
        Unpack(_folder, "another");
        InstallRecord.Read(moved).Should().BeNull();
        new LinuxUpdateInstaller(moved).Obstacle.Should().BeNull("it's updated like an unpacked tarball");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OtherFilesInTheFolder_AreLeftAlone(bool installed)
    {
        if (installed) Install();
        else Unpack(_folder, "old");
        Write(Path.Combine(_folder, "mine", ".notes.txt"), "");

        Installer().Obstacle.Should().Contain("mine/.notes.txt");
    }

    [Theory]
    [InlineData("opt", "can't change the folder it's in")]
    [InlineData("my bin", "my bin")]
    [InlineData("my data/applications", "my data/applications")]
    [InlineData("my data/icons/hicolor", "my data/icons/hicolor")]
    public void AnInstallThisUserCantChange_IsLeftAlone(string locked, string says)
    {
        Install();

        Locked(Path.Combine(_root, locked), () => Installer().Obstacle.Should().Contain(says));
    }

    [Fact]
    public async Task AnUpdateThatCantBeUnpacked_LeavesNothingBehind()
    {
        Unpack(_folder, "old");
        var tarball = Path.Combine(Download, "PolyTerm.tar.gz");
        Write(tarball, "not a tarball");

        await FluentActions.Awaiting(() => Installer().StartAsync(new(ReleaseVersion.Parse("1.5.0")!, tarball), Cancel))
            .Should().ThrowAsync<UpdateException>();

        Directory.EnumerateDirectories(Path.Combine(_root, "opt")).Should().Equal(_folder);
    }

    [Theory]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/polyterm.service\n", true)]
    [InlineData("0::/user.slice/user-1000.slice/user@1000.service/app.slice/app-gnome-polyterm-1234.scope\n", false)]
    [InlineData("0::/user.slice/user-1000.slice/session-3.scope\n", false)]
    [InlineData("0::/\n", false)]
    public void AService_IsTold_FromAScope(string cgroup, bool service) =>
        LinuxUpdateInstaller.IsService(cgroup).Should().Be(service);

    // The script.

    /// <summary>Runs the script while a stand-in for the old PolyTerm closes, and gives how the new one was started.</summary>
    private async Task<string> RunAsync()
    {
        Write(Path.Combine(Download, "PolyTerm.tar.gz"), "");
        using var old = Process.Start(new ProcessStartInfo("cat") { RedirectStandardInput = true })!;
        await LinuxUpdateInstaller.StartHelperAsync(
            _folder, Work, Download, old.Id, InstallRecord.Read(_folder)?.Arguments ?? [], Cancel);
        Version.Should().Be("old", "nothing changes until PolyTerm has closed");
        old.StandardInput.Close();

        var waited = Stopwatch.StartNew();
        while (!File.Exists(Started) && waited.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50, Cancel);
        Directory.EnumerateDirectories(Path.Combine(_root, "opt")).Should().Equal([_folder], "the other version is deleted");
        Directory.Exists(Download).Should().BeFalse();
        return File.ReadAllText(Started).Trim();
    }

    [Fact]
    public async Task AnUnpackedTarball_IsSwapped()
    {
        Unpack(_folder, "old");
        Unpack(Path.Combine(Work, "new"), "new");

        (await RunAsync()).Should().Be("new []");

        Version.Should().Be("new");
        InstallRecord.Read(_folder).Should().BeNull("it still isn't an installed copy");
    }

    [Fact]
    public async Task ASwapThatFailsHalfway_PutsTheOldVersionBack()
    {
        Unpack(_folder, "old");
        Directory.CreateDirectory(Work); // with no new version in it

        (await RunAsync()).Should().Be("old [--update-failed=failed]");

        Version.Should().Be("old");
    }

    [Fact]
    public async Task AnInstalledCopy_IsUpdatedWithItsLinksAndMenuEntry()
    {
        Install();
        var record = InstallRecord.Read(_folder);
        Unpack(Path.Combine(Work, "new"), "new");

        (await RunAsync()).Should().Be("new []");

        Version.Should().Be("new");
        InstallRecord.Read(_folder).Should().Be(record);
        File.ReadAllText(Path.Combine(Bin, "polyterm-mcp")).Should().Be("new");
        File.ReadAllText(Path.Combine(Data, "applications", "polyterm.desktop")).Should().Contain("Comment=new").And.Contain("my bin");
        File.ReadAllText(Path.Combine(Data, "icons", "hicolor", "256x256", "apps", "polyterm.png")).Should().Be("new");
    }

    [Fact]
    public async Task AnInstallThatIsRefused_KeepsTheOldVersion()
    {
        Install();
        Unpack(Path.Combine(Work, "new"), "new");
        File.Delete(Path.Combine(Work, "new", "cli", "polyterm"));

        (await RunAsync()).Should().Be("old [--update-failed=failed]");

        Version.Should().Be("old");
        Installer().Obstacle.Should().BeNull("it can be tried again");
    }

    [Fact]
    public async Task AnInstallThatOnlyFailsAtTheIcons_StartsTheNewVersion()
    {
        Install();
        Unpack(Path.Combine(Work, "new"), "new");
        // Something in the way of the icon that install.sh can't copy over.
        var icon = Path.Combine(Data, "icons", "hicolor", "256x256", "apps", "polyterm.png");
        File.Delete(icon);
        Write(Path.Combine(icon, "polyterm.png", "file"), "");

        (await RunAsync()).Should().Be("new []");
    }
}
