using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.Protocols.LocalShell.Tests;

/// <summary>
/// Runs real local shells through <see cref="LocalShellSession"/> (issues #2 and #23).
/// </summary>
public sealed class LocalShellSessionTests
{
    internal sealed class UnusedHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            throw new InvalidOperationException("Local shell sessions never evaluate a host key policy.");
    }

    [Fact]
    public async Task ConnectAsync_StartsARealShellProcess_AndProducesRealOutputWithoutCrashing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "this test exercises ConPtyTerminal specifically (cmd.exe) - see UnixPtyTerminalTests for the Linux/macOS equivalent.");

        var profile = new ConnectionProfile
        {
            Name = "local-shell-test",
            ProtocolId = "local-shell",
            Settings = new Dictionary<string, JsonElement>
            {
                ["shell"] = JsonSerializer.SerializeToElement("cmd.exe"),
            },
        };
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = profile,
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        };

        await using var session = new LocalShellSession(ctx, NullLogger<LocalShellSession>.Instance);
        await session.ConnectAsync(TestContext.Current.CancellationToken);

        session.State.Should().Be(SessionState.Connected);
        session.Terminal.Should().NotBeNull();

        var gotOutput = new TaskCompletionSource();
        session.Terminal!.OutputReceived += (_, data) =>
        {
            if (data.Length > 0)
                gotOutput.TrySetResult();
        };

        // Before the fix, the hosted cmd.exe crashed with STATUS_DLL_INIT_FAILED (0xC0000142) at
        // 0ms every time, so this would time out waiting forever for output that would never come.
        var completed = await Task.WhenAny(gotOutput.Task, Task.Delay(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        completed.Should().Be(gotOutput.Task, "the shell process should stay alive and emit real terminal output instead of crashing instantly");
    }

    [Fact]
    public async Task Exit_InTheShell_ClosesTheSession()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "this test exercises ConPtyTerminal specifically (cmd.exe) - see UnixPtyTerminalTests for the Linux/macOS equivalent.");

        var profile = new ConnectionProfile
        {
            Name = "local-shell-test",
            ProtocolId = "local-shell",
            Settings = new Dictionary<string, JsonElement>
            {
                ["shell"] = JsonSerializer.SerializeToElement("cmd.exe"),
            },
        };
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = profile,
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        };

        await using var session = new LocalShellSession(ctx, NullLogger<LocalShellSession>.Instance);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, e) =>
        {
            if (e.Current == SessionState.Closed)
                closed.TrySetResult();
        };
        await session.ConnectAsync(TestContext.Current.CancellationToken);
        session.Terminal!.OutputReceived += (_, _) => { };

        await session.Terminal.SendInputAsync("exit\r"u8.ToArray(), TestContext.Current.CancellationToken);

        // Issue #87: the session used to stay Connected after the shell exited, so the tab never showed it as closed.
        var completed = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        completed.Should().Be(closed.Task, "a shell that exits on its own should close the session");
        session.State.Should().Be(SessionState.Closed);
    }

    /// <summary>Arguments, and the ones existing connections have in "shell" (issue #860). %~1 is what cmd took as the script's first argument; "call" stops cmd /c from dropping the first and last quotes.</summary>
    [Theory]
    [InlineData("cmd.exe", "/c call \"{0}\" \"a b\" c", "first=a b=")]
    [InlineData("cmd.exe /c call \"{0}\"", "\"a b\" c", "first=a b=")]
    [InlineData("cmd.exe /c call \"{0}\" \"a b\" c", null, "first=a b=")]
    [InlineData("{0}", "\"a b\" c", "first=a b=")] // the program's own path has a space
    [InlineData("{0}", null, "first==")]
    public async Task Arguments_ReachTheProgram(string shell, string? arguments, string shown)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows takes one command line; see UnixPtyTerminalTests for Linux and macOS.");

        var folder = Directory.CreateTempSubdirectory("polyterm shell ");
        try
        {
            var script = Path.Combine(folder.FullName, "show.cmd");
            await File.WriteAllTextAsync(script, "@echo first=%~1=\r\n@pause >nul\r\n", TestContext.Current.CancellationToken);
            var ctx = new SessionContext
            {
                SessionId = Guid.NewGuid(),
                Profile = new ConnectionProfile
                {
                    Name = "local-shell-test",
                    ProtocolId = "local-shell",
                    Settings = new Dictionary<string, JsonElement>
                    {
                        ["shell"] = JsonSerializer.SerializeToElement(shell.Replace("{0}", script)),
                        ["arguments"] = JsonSerializer.SerializeToElement(arguments?.Replace("{0}", script)),
                    },
                },
                HostKeyPolicy = new UnusedHostKeyPolicy(),
            };
            await using (var session = new LocalShellSession(ctx, NullLogger<LocalShellSession>.Instance))
            {
                await session.ConnectAsync(TestContext.Current.CancellationToken);
                var output = new System.Text.StringBuilder();
                var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                session.Terminal!.OutputReceived += (_, data) =>
                {
                    lock (output)
                        if (output.Append(System.Text.Encoding.UTF8.GetString(data.Span)).ToString().Contains(shown, StringComparison.Ordinal))
                            found.TrySetResult();
                };
                await Task.WhenAny(found.Task, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
                lock (output) found.Task.IsCompleted.Should().BeTrue($"the output should have '{shown}' in it, and was: {output}");
            }
        }
        finally
        {
            try { folder.Delete(recursive: true); } catch (IOException) { /* cmd is still letting go of it */ }
        }
    }
}
