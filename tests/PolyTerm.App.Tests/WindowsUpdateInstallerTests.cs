using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AwesomeAssertions;
using PolyTerm.App.Updates;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>Installing an update on Windows (issue #691). The script's own tests only run there.</summary>
public sealed class WindowsUpdateInstallerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("polyterm-windows-update-tests-").FullName;
    /// <summary>A name with what PowerShell would trip over if it took it for anything but a name.</summary>
    private readonly string _folder;

    public WindowsUpdateInstallerTests()
    {
        _folder = Path.Combine(_root, "Poly [1] $x 'ë' & co");
        Fill(_folder, "old");
    }

    public void Dispose() => Updater.DeleteFolder(_root);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static void Write(string folder, string file, string text)
    {
        var path = Path.Combine(folder, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static void Fill(string folder, string version)
    {
        Write(folder, "PolyTerm.exe", version);
        Write(folder, Path.Combine("mcp", "polyterm-mcp.exe"), version);
        Write(folder, "MANIFEST.txt", "PolyTerm.exe\r\nmcp/polyterm-mcp.exe\r\n");
    }

    private WindowsUpdateInstaller Portable() => new(_folder + Path.DirectorySeparatorChar, null, null);

    [Theory]
    [InlineData(false, "", "")]
    [InlineData(true, " MSIINSTALLPERUSER=1", "1")]
    public void AnMsiInstall_IsKnownByItsFolder(bool forUser, string option, string closeFirst)
    {
        // The registry has it with a separator at the end, like AppContext.BaseDirectory.
        var here = _folder.ToUpperInvariant() + Path.DirectorySeparatorChar;
        // The other kind is on the computer too.
        var elsewhere = Path.Combine(_root, "elsewhere");
        var installer = new WindowsUpdateInstaller(_folder, forUser ? elsewhere : here, forUser ? here : elsewhere);

        installer.FileExtension.Should().Be(".msi");
        installer.Obstacle.Should().BeNull();
        var values = installer.MsiValues(Path.Combine(_root, "PolyTerm.msi"));
        values["MSIARGUMENTS"].Should().Be(
            $"/i \"{Path.Combine(_root, "PolyTerm.msi")}\" /passive MSIRMSHUTDOWN=1 REBOOT=ReallySuppress INSTALLFOLDER=\"{_folder}\"{option}");
        values["CLOSEFIRST"].Should().Be(closeFirst);
    }

    [Fact]
    public void APortableCopy_BesideAnMsiInstall_IsStillPortable()
    {
        var installer = new WindowsUpdateInstaller(
            _folder, Path.Combine(_root, "Program Files", "PolyTerm"), Path.Combine(_root, "Programs", "PolyTerm"));

        installer.FileExtension.Should().Be(".zip");
        installer.Obstacle.Should().BeNull();
        Directory.EnumerateDirectories(_root).Should().Equal([_folder], "trying the folder leaves nothing behind");
    }

    [Fact]
    public void AFolderWithOtherFilesInIt_IsLeftAlone()
    {
        Write(_folder, Path.Combine("mine", "notes.txt"), "");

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
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Making a link needs administrator rights there.");
        var link = Path.Combine(_root, "current");
        Directory.CreateSymbolicLink(link, _folder);

        new WindowsUpdateInstaller(link, null, null).Obstacle.Should().Contain("ordinary folder of its own");
    }

    [Fact]
    public void AFolderThatCantBeReplaced_IsLeftAlone()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Unix file permissions");
        if (OperatingSystem.IsWindows()) return; // for the platform analyzer
        var before = File.GetUnixFileMode(_root);
        File.SetUnixFileMode(_root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Portable().Obstacle.Should().Contain("can't change the folder it's in");
        }
        finally
        {
            File.SetUnixFileMode(_root, before);
        }
    }

    [Fact]
    public async Task AnUpdateThatCantBeUnpacked_LeavesNothingBehind()
    {
        var zip = Path.Combine(_root, "download", "PolyTerm.zip");
        Write(_root, Path.Combine("download", "PolyTerm.zip"), "not a zip");

        await FluentActions.Awaiting(() => Portable().StartAsync(new VerifiedUpdate(ReleaseVersion.Parse("1.5.0")!, zip), Cancel))
            .Should().ThrowAsync<InvalidDataException>();

        Directory.EnumerateDirectories(_root).Should().BeEquivalentTo([_folder, Path.GetDirectoryName(zip)]);
    }

    [Fact]
    public async Task AFileAddedSinceTheUpdateWasOffered_StopsIt()
    {
        var installer = Portable();
        installer.Obstacle.Should().BeNull();
        Write(_folder, "notes.txt", "");

        (await FluentActions.Awaiting(() => installer.StartAsync(new VerifiedUpdate(ReleaseVersion.Parse("1.5.0")!, "none"), Cancel))
            .Should().ThrowAsync<UpdateException>()).WithMessage("*notes.txt*");
    }

    [Theory]
    [InlineData("declined", "didn't get permission")]
    [InlineData("in-use", "is using PolyTerm's folder")]
    [InlineData("msi-1618", "busy installing something else")]
    [InlineData("msi-1603", "(error 1603)")]
    [InlineData("failed", "couldn't be put in place")]
    [InlineData("anything else", "couldn't be put in place")]
    public void EachFailure_HasItsWords(string reason, string words) =>
        FailedUpdate.Message(["--other", "--update-failed=" + reason]).Should().Contain(words);

    [Fact]
    public void StartedNormally_ThereIsNoFailure() => FailedUpdate.Message(["--other"]).Should().BeNull();

    // The script. A batch file stands in for PolyTerm.exe, and writes down how it was started.

    private string Started => Path.Combine(_root, "started.txt");
    private string StartedTmp => Path.Combine(_root, "started.tmp");
    private string MsiRan => Path.Combine(_root, "msiexec-ran.txt");
    private string PolyTermRan => Path.Combine(_root, "polyterm-ran.txt");
    private string Download => Path.Combine(_root, "download");
    private string New => Path.Combine(_root, "new");

    /// <summary>Runs the script while a stand-in for the old PolyTerm closes, and gives the new one's arguments.</summary>
    private async Task<string> RunAsync(Func<WindowsUpdateInstaller, Dictionary<string, string>> values, string? scriptPrelude = null)
    {
        foreach (var (folder, version) in new[] { (_folder, "old"), (New, "new") })
        {
            Fill(folder, version);
            // The relative paths only work if it was started in its own folder. Quote %CD% because _folder contains '&'.
            Write(folder, "PolyTerm.cmd",
                $"@echo \"%CD%\"> \"{PolyTermRan}\"\r\n" +
                $"@echo {version} [%*] [%POLYTERM_UPDATE_APP%]> ..\\started.tmp\r\n" +
                "@move /y ..\\started.tmp ..\\started.txt > nul\r\n" +
                "@exit\r\n");
        }
        Write(Download, "PolyTerm.zip", "");
        var all = values(Portable());
        all["APP"] = Path.Combine(_folder, "PolyTerm.cmd");

        using var old = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause") { RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true })!;
        var startup = Stopwatch.StartNew();
        using var helper = await WindowsUpdateInstaller.LaunchHelperAsync(all, old.Id, redirectError: true, Cancel, scriptPrelude);
        var readyMs = startup.ElapsedMilliseconds;
        var helperOutTask = helper.StandardOutput.ReadToEndAsync(Cancel);
        var helperErrTask = helper.StandardError.ReadToEndAsync(Cancel);

        try
        {
            File.ReadAllText(Path.Combine(_folder, "PolyTerm.exe")).Should().Be("old", "nothing changes until PolyTerm has closed");
            old.StandardInput.Close();

            var waited = Stopwatch.StartNew();
            long? oldExitedMs = null;
            long? msiRanMs = null;
            long? downloadGoneMs = null;
            long? helperExitedMs = null;
            long? polyTermRanMs = null;
            long? startedTmpMs = null;

            void RecordProgress()
            {
                var now = waited.ElapsedMilliseconds;
                if (oldExitedMs is null && old.HasExited) oldExitedMs = now;
                if (msiRanMs is null && File.Exists(MsiRan)) msiRanMs = now;
                if (downloadGoneMs is null && !Directory.Exists(Download)) downloadGoneMs = now;
                if (helperExitedMs is null && helper.HasExited) helperExitedMs = now;
                if (polyTermRanMs is null && File.Exists(PolyTermRan)) polyTermRanMs = now;
                if (startedTmpMs is null && File.Exists(StartedTmp)) startedTmpMs = now;
            }

            // It has taken more than 20 seconds on a CI runner.
            while (!File.Exists(Started) && waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                RecordProgress();
                await Task.Delay(50, Cancel);
            }
            RecordProgress();

            if (!File.Exists(Started))
            {
                // Record step timings, helper exit status and stderr so CI failures show where the script stopped (#773).
                string helperStatus;
                if (helper.HasExited)
                {
                    helperStatus = $"exited at {FormatMs(helperExitedMs)} (code {helper.ExitCode})";
                }
                else
                {
                    helperStatus = "still running (killed after timeout)";
                    TryKill(helper);
                }

                var helperOut = await ReadOutputAsync(helperOutTask);
                var helperErr = await ReadOutputAsync(helperErrTask);
                var polyTermCd = File.Exists(PolyTermRan) ? File.ReadAllText(PolyTermRan).Trim() : null;
                var entries = string.Join(", ", Directory.EnumerateFileSystemEntries(_root).Select(Path.GetFileName));
                var oldStatus = old.HasExited ? $"{FormatMs(oldExitedMs)} (code {old.ExitCode})" : "still running";
                var summary =
                    $"ready={readyMs} ms; oldExited={oldStatus}; msiRan={FormatMs(msiRanMs)}; " +
                    $"downloadGone={FormatMs(downloadGoneMs)}; helper={helperStatus}; " +
                    $"polyTermRan={FormatMs(polyTermRanMs)}" + (polyTermCd is not null ? $" (cd={polyTermCd})" : "") + "; " +
                    $"startedTmp={FormatMs(startedTmpMs)}; entries=[{entries}]" +
                    (helperOut.Length > 0 ? $"; helperStdout=[{helperOut}]" : "") +
                    (helperErr.Length > 0 ? $"; helperStderr=[{helperErr}]" : "");

                Assert.Fail($"PolyTerm wasn't started again within 60 seconds ({summary})");
            }

            Directory.Exists(Download).Should().BeFalse("the download is deleted");
            return File.ReadAllText(Started, Encoding.ASCII).Trim();
        }
        finally
        {
            if (!old.HasExited) TryKill(old);
            if (!helper.HasExited)
            {
                using var exitLimit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await helper.WaitForExitAsync(exitLimit.Token); }
                catch (OperationCanceledException) { }
                if (!helper.HasExited) TryKill(helper);
            }
            await DrainOutputAsync(helperOutTask);
            await DrainOutputAsync(helperErrTask);
        }
    }

    private static string FormatMs(long? ms) => ms is { } value ? $"{value} ms" : "never";

    private static void TryKill(Process process)
    {
        try { process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    private static async Task<string> ReadOutputAsync(Task<string> readTask)
    {
        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(2)));
        if (completed != readTask) return "<timed out reading pipe>";
        try { return (await readTask).Trim(); }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { return $"<{ex.GetType().Name}>"; }
    }

    private static async Task DrainOutputAsync(Task<string> readTask)
    {
        if (await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(2))) == readTask)
        {
            try { await readTask; }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
            return;
        }
        // Observe any later fault so UnhandledExceptionDiagnostics does not report an unobserved task exception.
        _ = readTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private string Msiexec(int code)
    {
        Write(_root, "msiexec.cmd", $"@echo ran> \"{MsiRan}\"\r\n@exit {code}\r\n");
        return Path.Combine(_root, "msiexec.cmd");
    }

    [Theory]
    [InlineData(0, "")]
    [InlineData(3010, "")]
    [InlineData(1602, "--update-failed=declined")]
    [InlineData(1603, "--update-failed=msi-1603")]
    public async Task AfterTheMsi_PolyTermStartsAgain_AndIsToldIfItFailed(int code, string arguments)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");

        (await RunAsync(i => new(i.MsiValues(Path.Combine(Download, "PolyTerm.msi"))) { ["MSIEXEC"] = Msiexec(code) }))
            .Should().Be($"old [{arguments}] []");
    }

    [Fact]
    public async Task ThePortableFolder_IsSwapped()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");

        (await RunAsync(i => i.ZipValues(Path.Combine(Download, "PolyTerm.zip"), New))).Should().Be("new [] []");

        Directory.EnumerateDirectories(_root).Should().Equal(_folder);
        File.ReadAllText(Path.Combine(_folder, "PolyTerm.exe")).Should().Be("new");
    }

    [Theory]
    [InlineData("polyterm-mcp.exe")]
    [InlineData("OpenConsole.exe")]
    public async Task AProgramStillRunningInThePortableFolder_IsStopped_ButNotOneElsewhere(string file)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");
        var elsewhere = Directory.CreateTempSubdirectory("polyterm-elsewhere");
        var running = new List<Process>();
        try
        {
            foreach (var folder in new[] { _folder, elsewhere.FullName })
            {
                // Something small that waits until it's stopped.
                var program = Path.Combine(folder, file);
                File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), program);
                running.Add(Process.Start(new ProcessStartInfo(program, "-t 127.0.0.1") { RedirectStandardOutput = true, CreateNoWindow = true })!);
            }

            (await RunAsync(i => i.ZipValues(Path.Combine(Download, "PolyTerm.zip"), New))).Should().Be("new [] []");

            running.Select(process => process.HasExited).Should().Equal(true, false);
            Directory.EnumerateDirectories(_root).Should().Equal(_folder);
        }
        finally
        {
            foreach (var process in running)
            {
                TryKill(process);
                process.WaitForExit(5000);
                process.Dispose();
            }
            Updater.DeleteFolder(elsewhere.FullName);
        }
    }

    [Fact]
    public async Task APortableFolderInUse_IsLeftAsItWas()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");
        using var open = new FileStream(Path.Combine(_folder, "MANIFEST.txt"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        (await RunAsync(i => i.ZipValues(Path.Combine(Download, "PolyTerm.zip"), New))).Should().Be("old [--update-failed=in-use] []");

        Directory.EnumerateDirectories(_root).Should().Equal(_folder);
    }

    [Fact]
    public async Task ASwapThatFailsHalfway_PutsTheOldVersionBack()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");
        FileStream? open = null;
        try
        {
            (await RunAsync(i =>
            {
                open = new FileStream(Path.Combine(New, "PolyTerm.exe"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return i.ZipValues(Path.Combine(Download, "PolyTerm.zip"), New);
            })).Should().Be("old [--update-failed=failed] []");
        }
        finally
        {
            open?.Dispose();
        }
        File.ReadAllText(Path.Combine(_folder, "PolyTerm.exe")).Should().Be("old");
    }

    [Fact]
    public async Task WhenWaitProcessThrowsAfterPolyTermHasExited_TheUpdateStillRuns()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");
        // Shadow Wait-Process to reproduce the race where PolyTerm exits just as Wait-Process begins (#773),
        // under ConstrainedLanguage to verify the catch path uses no disallowed .NET calls.
        const string prelude = """
            $ExecutionContext.SessionState.LanguageMode = 'ConstrainedLanguage'
            function Wait-Process($InputObject, $Timeout) {
                Microsoft.PowerShell.Management\Wait-Process -InputObject $InputObject -Timeout $Timeout
                throw 'Cannot process request because the process has exited.'
            }
            """;

        (await RunAsync(i => new(i.MsiValues(Path.Combine(Download, "PolyTerm.msi"))) { ["MSIEXEC"] = Msiexec(0) }, prelude))
            .Should().Be("old [] []");
        File.Exists(MsiRan).Should().BeTrue("the MSI step still ran after the caught Wait-Process error");
    }

    [Fact]
    public async Task WhenPolyTermDoesNotClose_TheScriptCleansUpAndStops()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows PowerShell");
        // Shorten the Wait-Process timeout to exercise the real timeout catch path without waiting 120 s (#773).
        const string prelude = """
            $ExecutionContext.SessionState.LanguageMode = 'ConstrainedLanguage'
            function Wait-Process($InputObject, $Timeout) {
                Microsoft.PowerShell.Management\Wait-Process -InputObject $InputObject -Timeout 1
            }
            """;
        foreach (var (folder, version) in new[] { (_folder, "old"), (New, "new") })
        {
            Fill(folder, version);
            Write(folder, "PolyTerm.cmd", $"@echo {version}> ..\\started.txt\r\n@exit\r\n");
        }
        Write(Download, "PolyTerm.zip", "");
        var all = Portable().ZipValues(Path.Combine(Download, "PolyTerm.zip"), New);
        all["APP"] = Path.Combine(_folder, "PolyTerm.cmd");

        using var old = Process.Start(new ProcessStartInfo("cmd.exe", "/c pause")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        })!;
        using var helper = await WindowsUpdateInstaller.LaunchHelperAsync(all, old.Id, redirectError: true, Cancel, prelude);
        var helperOutTask = helper.StandardOutput.ReadToEndAsync(Cancel);
        var helperErrTask = helper.StandardError.ReadToEndAsync(Cancel);
        try
        {
            using var waitLimit = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
            waitLimit.CancelAfter(TimeSpan.FromSeconds(30));
            await helper.WaitForExitAsync(waitLimit.Token);

            helper.ExitCode.Should().Be(1);
            (await ReadOutputAsync(helperErrTask)).Should().Contain("Wait-Process");
            Directory.Exists(Download).Should().BeFalse("a timed-out update deletes the download");
            Directory.Exists(New).Should().BeFalse("a timed-out portable update deletes the unpacked folder");
            File.Exists(Started).Should().BeFalse("PolyTerm is not started again when it never closed");
            File.ReadAllText(Path.Combine(_folder, "PolyTerm.exe")).Should().Be("old");
        }
        finally
        {
            old.StandardInput.Close();
            if (!old.HasExited) TryKill(old);
            if (!helper.HasExited) TryKill(helper);
            await DrainOutputAsync(helperOutTask);
            await DrainOutputAsync(helperErrTask);
        }
    }
}
