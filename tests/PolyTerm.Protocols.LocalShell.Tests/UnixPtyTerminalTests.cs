using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PolyTerm.Engine;
using PolyTerm.Protocols.LocalShell;
using Xunit;

namespace PolyTerm.Protocols.LocalShell.Tests;

/// <summary>
/// Real, live coverage of the Linux/macOS local shell session, backed by <c>UnixPtyTerminal</c>'s
/// real <c>forkpty()</c> implementation (issue #69) - closes out the "zero automated test coverage of
/// this path, on either platform" gap that issue's own description flagged, replacing the earlier M0
/// <c>script(1)</c>-wrapping placeholder that had none. Goes through the public
/// <see cref="LocalShellSession"/>/<see cref="ITerminalChannel"/> API throughout, the same way
/// <c>LocalShellSessionTests</c> (the Windows/ConPTY equivalent) does - no <c>InternalsVisibleTo</c>
/// needed, <c>UnixPtyTerminal</c> itself stays internal.
/// </summary>
public sealed class UnixPtyTerminalTests
{
    private sealed class UnusedHostKeyPolicy : IHostKeyPolicy
    {
        public Task<HostKeyDecision> EvaluateAsync(HostKeyInfo key, CancellationToken ct = default) =>
            throw new InvalidOperationException("Local shell sessions never evaluate a host key policy.");
    }

    private static bool ShouldSkip(out string reason)
    {
        if (OperatingSystem.IsWindows())
        {
            reason = "this test exercises UnixPtyTerminal specifically - see LocalShellSessionTests for the Windows/ConPTY equivalent.";
            return true;
        }
        reason = "";
        return false;
    }

    // /bin/sh (not $SHELL) by default - the one shell guaranteed to exist and behave predictably
    // (POSIX `stty size` output shape) across every real Linux/macOS box, unlike bash/zsh/etc.
    private static async Task<LocalShellSession> ConnectAsync(string shell = "/bin/sh", string? arguments = null, string? workingDir = null)
    {
        var profile = new ConnectionProfile
        {
            Name = "unix-pty-test",
            ProtocolId = "local-shell",
            Settings = new Dictionary<string, JsonElement>
            {
                ["shell"] = JsonSerializer.SerializeToElement(shell),
                ["arguments"] = JsonSerializer.SerializeToElement(arguments),
                ["workingDir"] = JsonSerializer.SerializeToElement(workingDir),
            },
        };
        var ctx = new SessionContext
        {
            SessionId = Guid.NewGuid(),
            Profile = profile,
            HostKeyPolicy = new UnusedHostKeyPolicy(),
        };

        var session = new LocalShellSession(ctx, NullLogger<LocalShellSession>.Instance);
        await session.ConnectAsync();
        return session;
    }

    /// <summary>Accumulates OutputReceived bytes as text and waits until <paramref name="contains"/> shows up, or times out.</summary>
    private static async Task<string> WaitForOutputContainingAsync(ITerminalChannel terminal, string contains, TimeSpan timeout)
    {
        var buffer = new StringBuilder();
        var found = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOutput(object? _, ReadOnlyMemory<byte> data)
        {
            lock (buffer)
            {
                buffer.Append(Encoding.UTF8.GetString(data.Span));
                if (buffer.ToString().Contains(contains, StringComparison.Ordinal))
                    found.TrySetResult();
            }
        }
        terminal.OutputReceived += OnOutput;
        try
        {
            var completed = await Task.WhenAny(found.Task, Task.Delay(timeout));
            completed.Should().Be(found.Task, $"terminal output should have contained '{contains}' within {timeout} - actual output so far:\n{buffer}");
            lock (buffer) return buffer.ToString();
        }
        finally
        {
            terminal.OutputReceived -= OnOutput;
        }
    }

    // Prints each argument it was given, in brackets.
    private const string Show = "-c 'printf \"<%s>\" \"$@\"; echo END; read x' sh ";

    [Theory]
    [InlineData("one two", "<one><two>END")]
    [InlineData("  one   two  ", "<one><two>END")]
    [InlineData("'a b' \"c d\" e\\ f", "<a b><c d><e f>END")]
    [InlineData("pre'a b'post '' \"\"", "<prea bpost><><>END")]
    [InlineData("\"say \\\"hi\\\" \\\\ \\n\" 'it\\'", "<say \"hi\" \\ \\n><it\\>END")]
    [InlineData("$HOME *", "<$HOME><*>END")]
    [InlineData("caf\u00e9", "<caf\u00e9>END")]
    public async Task Arguments_AreSplitAsAShellDoes_ButNotExpanded(string arguments, string shown)
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync(arguments: Show + arguments);

        await WaitForOutputContainingAsync(session.Terminal!, shown, TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task AnUnclosedQuote_IsReported()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        var connect = () => ConnectAsync(arguments: "-c 'echo");

        (await connect.Should().ThrowAsync<FormatException>()).WithMessage("*opening ' without a closing one*");
    }

    [Fact]
    public async Task AProgramWithoutAFolder_IsFoundInPath_AndTildeIsTheHomeFolder()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync("sh", "-c 'echo in=$PWD=; read x'", "~");

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        await WaitForOutputContainingAsync(session.Terminal!, $"in={home}=", TimeSpan.FromSeconds(20));
    }

    [Theory]
    [InlineData("no-such-program-860", "*Couldn't find*full path*")]
    [InlineData("/no/such/program", "*no program at*")]
    [InlineData("/etc/passwd", "*can't be run*chmod +x*")]
    [InlineData("/bin/sh -c true", "*no program at*")]
    public async Task AProgramThatCantBeStarted_IsReported(string program, string message)
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        var connect = () => ConnectAsync(program);

        (await connect.Should().ThrowAsync<IOException>()).WithMessage(message);
    }

    [Fact]
    public async Task ConnectAsync_StartsARealShellProcess_AndProducesRealOutputWithoutCrashing()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync();

        session.State.Should().Be(SessionState.Connected);
        session.Terminal.Should().NotBeNull();

        var gotOutput = new TaskCompletionSource();
        session.Terminal!.OutputReceived += (_, data) =>
        {
            if (data.Length > 0)
                gotOutput.TrySetResult();
        };

        var completed = await Task.WhenAny(gotOutput.Task, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        completed.Should().Be(gotOutput.Task, "the forked shell should stay alive and emit real PTY output (a prompt, at minimum) instead of exiting or crashing instantly");
    }

    [Fact]
    public async Task SendInputAsync_RoundTripsARealCommand_ThroughTheForkedShell()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync();
        var terminal = session.Terminal!;

        // A distinctive marker (not just "hello") so this can't false-positive match shell startup
        // noise (motd, prompt text, etc.) that happens to already be sitting in the PTY buffer.
        const string marker = "polyterm-unix-pty-roundtrip-8f3a1c";
        await terminal.SendInputAsync(Encoding.UTF8.GetBytes($"echo {marker}\n"), TestContext.Current.CancellationToken);

        var output = await WaitForOutputContainingAsync(terminal, marker, TimeSpan.FromSeconds(20));
        output.Should().Contain(marker, "the shell should have echoed back what was actually typed into it, proving Input reaches the forked process and Output reads its real response");
    }

    [Fact]
    public async Task Exit_InTheShell_ClosesTheSession()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.StateChanged += (_, e) =>
        {
            if (e.Current == SessionState.Closed)
                closed.TrySetResult();
        };
        session.Terminal!.OutputReceived += (_, _) => { };

        await session.Terminal.SendInputAsync(Encoding.UTF8.GetBytes("exit\n"), TestContext.Current.CancellationToken);

        var completed = await Task.WhenAny(closed.Task, Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        completed.Should().Be(closed.Task, "a shell that exits on its own should close the session, the way an SSH session closes when its remote shell ends, instead of staying Connected over a dead PTY (issue #87)");
        session.State.Should().Be(SessionState.Closed);
    }

    [Fact]
    public async Task SendInputAsync_AfterTheSessionClosed_ReturnsWithoutThrowing()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        // Typing `exit` can tear the PTY down between SendInputAsync's write and flush (#356). Closing
        // first makes that race deterministic: input to a closed session has nowhere to go and is dropped.
        await using var session = await ConnectAsync();
        var terminal = session.Terminal!;
        await session.DisconnectAsync(TestContext.Current.CancellationToken);

        var send = async () => await terminal.SendInputAsync(Encoding.UTF8.GetBytes("echo hi\n"), TestContext.Current.CancellationToken);
        await send.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ShellThatExitsBeforeAnyoneSubscribes_StillDeliversItsOutput()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        // A shell that exits at startup (a bad shell setting, a failing rc file) can exit before the
        // terminal surface subscribes. Its output must still be read before the session closes (#356).
        // /usr/bin/env prints and exits at once; the delay makes sure it has gone before we subscribe,
        // while staying inside the session's 1 s drain bound.
        await using var session = await ConnectAsync("/usr/bin/env");
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);

        await WaitForOutputContainingAsync(session.Terminal!, "TERM=", TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Term_IsXterm256Color_EvenWhenPolyTermInheritedAnotherTerminalsTerm()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        // PolyTerm launched from Ghostty inherits TERM=xterm-ghostty (issue #87). The shell must see
        // PolyTerm's own terminal type, not the launching terminal's. /usr/bin/env stands in for the
        // shell because it prints the environment exactly as the child received it, duplicates
        // included: a real shell hides the bug or not depending on which duplicate it keeps (zsh keeps
        // the first, bash the last).
        var original = Environment.GetEnvironmentVariable("TERM");
        Environment.SetEnvironmentVariable("TERM", "xterm-ghostty");
        LocalShellSession session;
        try
        {
            session = await ConnectAsync("/usr/bin/env");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERM", original);
        }

        await using (session)
        {
            var output = await WaitForOutputContainingAsync(session.Terminal!, "TERM=xterm-256color", TimeSpan.FromSeconds(20));
            output.Should().NotContain("TERM=xterm-ghostty");
        }
    }

    [Theory]
    [InlineData(1)] // SIGHUP
    [InlineData(2)] // SIGINT, which is Ctrl+C
    [InlineData(3)] // SIGQUIT
    [InlineData(13)] // SIGPIPE
    public async Task Signals_StopProgramsInTheShell_EvenWhenPolyTermItselfIgnoresThem(int signal)
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        // A program inherits which signals are ignored from the one that started it. PolyTerm restarted by an
        // update ignored Ctrl+C, and so did everything in its local shells (#855).
        var original = new byte[256]; // More than a struct sigaction takes. Only ever handed back.
        sigaction(signal, null, original).Should().Be(0);
        LocalShellSession session;
        try
        {
            _ = NativeSignal(signal, handler: 1); // SIG_IGN
            session = await ConnectAsync();
        }
        finally
        {
            sigaction(signal, original, null).Should().Be(0);
        }

        await using (session)
        {
            // On lines of their own: a shell can drop the rest of a line when SIGINT ends a program in it.
            await session.Terminal!.SendInputAsync(
                Encoding.UTF8.GetBytes($"ulimit -c 0\nsh -c 'kill -{signal} $$'\necho \"status=$?.\"\n"), TestContext.Current.CancellationToken);

            var output = await WaitForOutputContainingAsync(session.Terminal, ".\r\n", TimeSpan.FromSeconds(20));
            output.Should().Contain($"status={128 + signal}.", "the signal should have ended the program, not been ignored");
        }
    }

    [DllImport("libc")]
    private static extern int sigaction(int signal, byte[]? action, byte[]? previous);

    [DllImport("libc", EntryPoint = "signal")]
    private static extern nint NativeSignal(int signal, nint handler);

    [Fact]
    public async Task ResizeAsync_AfterTheSessionClosed_ReturnsWithoutThrowing()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        // A closing tab can still be laid out, so the terminal surface resizes a channel that was already
        // disposed. ResizeAsync isn't async, so a throw would reach the layout pass and end the process (#522).
        await using var session = await ConnectAsync();
        var terminal = session.Terminal!;
        await session.DisconnectAsync(TestContext.Current.CancellationToken);

        // Not awaited, as the surface calls it: it must not throw synchronously, nor fault the task.
        Action resizeWithoutAwaiting = () => _ = terminal.ResizeAsync(100, 40, TestContext.Current.CancellationToken).AsTask();
        resizeWithoutAwaiting.Should().NotThrow();
        var awaited = async () => await terminal.ResizeAsync(100, 40, TestContext.Current.CancellationToken);
        await awaited.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ResizeAsync_ActuallyReachesTheKernelPtyRecord_UnlikeTheOldNoOpPlaceholder()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);

        await using var session = await ConnectAsync();
        var terminal = session.Terminal!;

        // LocalShellSession.CreateUnixPtyGuarded hardcodes the initial size to 80x24 - `stty size`
        // reports "ROWS COLS", so the initial query should show 24 80.
        await terminal.SendInputAsync(Encoding.UTF8.GetBytes("stty size\n"), TestContext.Current.CancellationToken);
        var before = await WaitForOutputContainingAsync(terminal, "24 80", TimeSpan.FromSeconds(20));
        before.Should().Contain("24 80", "the PTY should start at LocalShellSession's hardcoded initial 80x24 size");

        await terminal.ResizeAsync(100, 40, TestContext.Current.CancellationToken);

        // ioctl(TIOCSWINSZ) delivers SIGWINCH to the shell's foreground process group asynchronously -
        // give the shell a moment to actually handle it before typing the next command, rather than
        // racing it. (This test's real macOS failure, chased down via a real CI diagnostic, turned out
        // to be a different bug entirely - ioctl()'s real variadic signature being unreliable to call
        // directly via P/Invoke on Apple Silicon, fixed in UnixPtyTerminal.Resize() itself via
        // native/PolyTerm-pty-shim; see that method's own doc comment. This delay and the generous
        // TimeSpan.FromSeconds(20) timeouts below - bumped from 10s after this test also flaked once
        // on a loaded Ubuntu CI runner with a near-empty buffer - are separate, ordinary CI headroom.)
        await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);

        // Before the real ioctl(TIOCSWINSZ) implementation, Resize() was a documented no-op (issue
        // #69) - this specific assertion is exactly what would have failed against that placeholder,
        // since the shell would still report the original 24 80 forever.
        await terminal.SendInputAsync(Encoding.UTF8.GetBytes("stty size\n"), TestContext.Current.CancellationToken);
        var after = await WaitForOutputContainingAsync(terminal, "40 100", TimeSpan.FromSeconds(20));
        after.Should().Contain("40 100", "ResizeAsync should reach the kernel's real PTY winsize record via ioctl(TIOCSWINSZ), not silently do nothing");
    }

    /// <summary>How PolyTerm notices that a program was killed (issue #871).</summary>
    [Fact]
    public async Task ShellInFront_IsFalseWhileAProgramRuns_AndTrueOnceItIsKilled()
    {
        if (ShouldSkip(out var reason)) Assert.Skip(reason);
        await using var session = await ConnectAsync();
        var terminal = session.Terminal!;
        terminal.OutputReceived += (_, _) => { };

        async Task UntilAsync(bool front)
        {
            for (var i = 0; i < 500 && terminal.ShellInFront != front; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
            terminal.ShellInFront.Should().Be(front);
        }

        await UntilAsync(true);
        await terminal.SendInputAsync(Encoding.UTF8.GetBytes("sh -c 'sleep 1; kill -9 $$'\n"), TestContext.Current.CancellationToken);
        await UntilAsync(false);
        await UntilAsync(true);

        await session.DisconnectAsync(TestContext.Current.CancellationToken);
        terminal.ShellInFront.Should().BeNull();
    }
}
