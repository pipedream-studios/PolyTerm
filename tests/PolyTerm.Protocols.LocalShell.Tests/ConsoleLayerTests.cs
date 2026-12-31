using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.LocalShell.Platform;
using Xunit;

namespace PolyTerm.Protocols.LocalShell.Tests;

/// <summary>
/// The newer console layer that ships beside PolyTerm on Windows, and going back to the one built into Windows when it
/// doesn't work (issue #884). Each test loads its own copy, with a real cmd.exe in it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ConsoleLayerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("polyterm layer ").FullName;

    private string Host => Path.Combine(_folder, "OpenConsole.exe");

    public ConsoleLayerTests()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var file in new[] { "conpty.dll", "OpenConsole.exe" })
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), Path.Combine(_folder, file));
    }

    public void Dispose()
    {
        // conpty.dll stays loaded, so on Windows it can't be deleted.
        try { Directory.Delete(_folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void OnlyOnWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows has a console layer.");

    private static ConPtyTerminal Start(ConsoleLayer? layer, string shell = "cmd.exe") =>
        ConPtyTerminal.Start(shell, null, null, 80, 24, NullLogger.Instance, layer);

    private List<Process> Hosts() => [.. Process.GetProcessesByName("OpenConsole").Where(process =>
    {
        try { return string.Equals(process.MainModule?.FileName, Host, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { return false; }
    })];

    private static async Task<bool> UntilAsync(Func<bool> done)
    {
        for (var waited = Stopwatch.StartNew(); waited.Elapsed < TimeSpan.FromSeconds(20);)
        {
            if (done()) return true;
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        return false;
    }

    /// <summary>Has the shell work something out, so that seeing the command itself doesn't count.</summary>
    private static async Task ShouldWorkAsync(LocalShellTerminalChannel channel)
    {
        var output = new StringBuilder();
        channel.OutputReceived += (_, data) => { lock (output) output.Append(Encoding.UTF8.GetString(data.Span)); };
        await channel.SendInputAsync("set /a 6*7000\r"u8.ToArray(), TestContext.Current.CancellationToken);
        var answered = await UntilAsync(() => { lock (output) return output.ToString().Contains("42000", StringComparison.Ordinal); });
        lock (output) answered.Should().BeTrue($"the shell should answer, and its output was: {output}");
    }

    [Fact]
    public async Task AShell_RunsInTheShippedLayer_AndEndingItIsNotAFailure()
    {
        OnlyOnWindows();
        ConsoleLayer.Shipped.Should().NotBeNull("the build puts its files beside the program");
        var layer = ConsoleLayer.Load(_folder)!;
        using (var channel = new LocalShellTerminalChannel(Start(layer)))
        {
            Hosts().Should().ContainSingle();
            await ShouldWorkAsync(channel);
        }
        (await UntilAsync(() => Hosts().Count == 0)).Should().BeTrue("closing the tab ends the layer");

        var pty = Start(layer);
        using (var channel = new LocalShellTerminalChannel(pty))
        {
            await ShouldWorkAsync(channel);
            await channel.SendInputAsync("exit\r"u8.ToArray(), TestContext.Current.CancellationToken);
            await pty.WaitForExitAsync(TestContext.Current.CancellationToken);
            await channel.WaitForOutputDrainedAsync(TimeSpan.FromSeconds(1));
        }
        layer.HasFailed.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)] // Windows can't run it
    [InlineData(true)]  // it runs, prints an error and ends
    public async Task ALayerThatDoesNotStart_IsReplacedByWindowsOwn_InTheSameTab(bool runs)
    {
        OnlyOnWindows();
        if (runs) File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), Host, overwrite: true);
        else await File.WriteAllTextAsync(Host, "not a program", TestContext.Current.CancellationToken);
        var layer = ConsoleLayer.Load(_folder)!;

        using var channel = new LocalShellTerminalChannel(Start(layer));

        layer.HasFailed.Should().BeTrue("the next shells shouldn't try it again");
        await ShouldWorkAsync(channel);
    }

    [Fact]
    public async Task ALayerThatEndsLater_IsNotUsedForTheNextShell()
    {
        OnlyOnWindows();
        var layer = ConsoleLayer.Load(_folder)!;
        using var first = new LocalShellTerminalChannel(Start(layer));
        await ShouldWorkAsync(first);

        foreach (var host in Hosts()) host.Kill();

        (await UntilAsync(() => layer.HasFailed)).Should().BeTrue();
        using var second = new LocalShellTerminalChannel(Start(layer));
        Hosts().Should().BeEmpty();
        await ShouldWorkAsync(second);
    }

    [Fact]
    public void AShellThatDoesNotExist_IsNotTheLayersFault()
    {
        OnlyOnWindows();
        var layer = ConsoleLayer.Load(_folder)!;

        var start = () => Start(layer, "no-such-shell.exe");

        start.Should().Throw<Win32Exception>().WithMessage("*no-such-shell.exe*");
        layer.HasFailed.Should().BeFalse();
    }

    [Fact]
    public async Task ClosingASession_WhileItsShellStarts_LeavesNoShellBehind()
    {
        OnlyOnWindows();
        // Under a name of its own, so that no other test's shell counts.
        var name = "shell" + Guid.NewGuid().ToString("N");
        var shell = Path.Combine(_folder, name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), shell);
        var profile = new ConnectionProfile { Name = "closed early", ProtocolId = "local-shell" };
        profile.Settings["shell"] = JsonSerializer.SerializeToElement(shell);
        await using var session = new LocalShellSession(
            new SessionContext { SessionId = Guid.NewGuid(), Profile = profile, HostKeyPolicy = new LocalShellSessionTests.UnusedHostKeyPolicy() },
            NullLogger<LocalShellSession>.Instance);

        var connecting = session.ConnectAsync(TestContext.Current.CancellationToken);
        await session.DisconnectAsync(TestContext.Current.CancellationToken);
        try { await connecting; }
        catch (OperationCanceledException) { }

        session.State.Should().Be(SessionState.Closed);
        (await UntilAsync(() => Process.GetProcessesByName(name).Length == 0)).Should().BeTrue();
    }

    /// <summary>
    /// A shell closed before it has attached to its console isn't told to end (issue #903). It takes several starting at
    /// once to hit that, and then only some of the time.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosingShells_AsTheyStart_LeavesNoneBehind(bool shipped)
    {
        OnlyOnWindows();
        var layer = shipped ? ConsoleLayer.Load(_folder) : null;
        var name = "shell" + Guid.NewGuid().ToString("N");
        var shell = Path.Combine(_folder, name + ".exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), shell);

        await Parallel.ForAsync(0, 60, new ParallelOptions
        {
            MaxDegreeOfParallelism = 6,
            CancellationToken = TestContext.Current.CancellationToken,
        }, (_, _) =>
        {
            Start(layer, shell).Dispose();
            return ValueTask.CompletedTask;
        });

        (await UntilAsync(() => Process.GetProcessesByName(name).Length == 0)).Should().BeTrue();
    }

    [Theory]
    [InlineData("conpty.dll")]
    [InlineData("OpenConsole.exe")]
    public async Task WithAFileMissing_WindowsOwnIsUsed(string file)
    {
        OnlyOnWindows();
        File.Delete(Path.Combine(_folder, file));

        ConsoleLayer.Load(_folder).Should().BeNull();
        using var channel = new LocalShellTerminalChannel(Start(null));
        await ShouldWorkAsync(channel);
    }
}
