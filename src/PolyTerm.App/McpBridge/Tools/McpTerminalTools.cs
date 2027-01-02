using System.Text;
using System.Text.Json;
using PolyTerm.App.McpBridge.Approval;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>The <c>terminal_*</c> tools, for any session with a <see cref="IProtocolSession.Terminal"/> channel.</summary>
internal sealed class McpTerminalTools(McpSessionTracker tracker, McpApprovalCheck approvals, McpAuditLogger audit)
{
    /// <summary>How long a call that may become a task follows its command, if the client gives no <c>timeout_seconds</c>.</summary>
    public static readonly TimeSpan DefaultTaskRunLimit = TimeSpan.FromHours(1);

    public const string CancelledBeforeCommand = "Cancelled before the command was sent to the terminal.";

    /// <summary>How long a cancelled command has to stop after Ctrl+C before the session's next call may start.</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Returns the last <c>lines</c> lines of the session's output, counting the current unfinished line
    /// (<see cref="TerminalOutputBuffer.PendingLine"/>) as the last one when it isn't blank - that's usually a
    /// prompt with no newline after it (a network device's <c>switch&gt;</c>, <c>Password: </c>, a pager's
    /// <c>--More--</c>), and leaving it out hid exactly what an agent needed to see (#229). Only <c>text</c> reaches
    /// MCP clients (PolyTerm.Mcp forwards nothing else), so the prompt is part of it rather than a separate field.
    /// </summary>
    public object TerminalRead(JsonElement @params)
    {
        var sessionId = SessionIdParam.Get(@params);
        var lines     = @params.TryGetProperty("lines", out var l) ? l.GetInt32() : 50;

        var buffer  = tracker.GetEntry(sessionId).Buffer;
        var pending = buffer.VisiblePendingLine;
        if (pending is null)
            return new { text = string.Join('\n', buffer.GetRecentLines(lines)) };

        var committed = lines > 1 ? buffer.GetRecentLines(lines - 1) : [];
        return new { text = string.Join('\n', lines > 0 ? committed.Append(pending) : committed) };
    }

    /// <summary>
    /// Sends a command and waits for it to finish, then returns everything written since it was sent, its exit
    /// code and the shell kind used. Completion comes from a marker appended to the command
    /// (<see cref="ShellSentinel"/>), with the session's shell identified by a one-off probe the first time. For
    /// an unrecognised shell, <c>shell: "none"</c>, or a command that starts or leaves a shell
    /// (<see cref="ShellSentinel.SwitchesShell"/>) it falls back to waiting for output to settle - polling
    /// every 150 ms until 500 ms pass with no new lines - with no exit code. Either way it gives up after
    /// <c>timeout_seconds</c>, returning what has arrived so far plus the current unfinished line (a prompt for
    /// input, say) with <c>timed_out: true</c>. A call that may become a task (<paramref name="task"/>) and gives no
    /// <c>timeout_seconds</c> is followed for <see cref="DefaultTaskRunLimit"/> instead of 30 seconds, and also ends
    /// when its shell does.
    /// </summary>
    public async Task<TerminalExecuteResult> TerminalExecuteAsync(JsonElement @params, McpTask? task, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var command   = @params.GetProperty("command").GetString()!;
        var timeout   = @params.TryGetProperty("timeout_seconds", out var t) ? t.GetInt32()
                      : task is null ? 30 : (int)DefaultTaskRunLimit.TotalSeconds;
        var shellArg  = @params.TryGetProperty("shell", out var sh) ? sh.GetString() : null;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        task?.Report("Waiting for approval in PolyTerm.");
        var approval = await approvals.CheckAsync(McpAction.TerminalExecute, entry, command, ct).ConfigureAwait(false);
        task?.Report("Preparing the session's shell.");

        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        var switches = ShellSentinel.SwitchesShell(command);
        var shell    = switches ? ShellKind.Unknown
                     : ParseShellArg(shellArg) ?? entry.Shell ?? await ProbeShellAsync(entry, ct).ConfigureAwait(false);
        var token    = ShellSentinel.NewToken();
        var wrapped  = ShellSentinel.Wrap(command, shell, token);

        var startLine = entry.Buffer.TotalLinesWritten;
        var shellLost = entry.ShellLost;

        if (task is not null && shellLost.IsCompleted)
            throw new InvalidOperationException("The session closed before the command was sent.");

        // From here a cancelled task has to stop a command, not just drop a call.
        if (task is not null && !task.TryCommit())
            throw new CallCancelledException(CancelledBeforeCommand);
        await SendLineAsync(entry, wrapped.Text, ct).ConfigureAwait(false);
        task?.Report("Running.");
        task?.MarkUnderWay();

        if (switches)
            entry.Shell = null;

        // With no marker, output going quiet is the only sign that the command has finished.
        var isDone = shell == ShellKind.Unknown ? QuietFor(entry, TimeSpan.FromMilliseconds(500)) : MarkerArrived(entry, startLine, token);
        FollowEnd end;
        try
        {
            end = await FollowCommandAsync(entry, command, isDone, deadline, shellLost, task, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The command may have entered a different shell or REPL (e.g. python3 -q); probe again next time
            // just as when it times out below (issue #423).
            entry.Shell = null;
            throw;
        }

        if (end == FollowEnd.Done && shell != ShellKind.Unknown)
        {
            var lines = entry.Buffer.GetLinesSince(startLine);
            if (ShellSentinel.TryFindMarker(lines, token, out var exitCode, out var markerLine, out var before))
            {
                return Result(ShellSentinel.CleanOutput(lines, markerLine, before, wrapped.Suffix, token)) with { ExitCode = exitCode };
            }
        }

        // Still running, waiting for input, or the marker was rejected by a shell other than the one probed -
        // probe again next time rather than trusting the cached kind.
        if (shell != ShellKind.Unknown)
            entry.Shell = null;

        // The prompt left after the command shows that it finished, or that it's waiting for input instead (#233).
        var sofar = entry.Buffer.GetLinesSince(startLine).Select(l => ShellSentinel.StripSuffix(l, wrapped.Suffix, token)).ToList();
        if (entry.Buffer.VisiblePendingLine is { } pending)
            sofar.Add(pending);
        return Result(sofar) with
        {
            TimedOut    = end == FollowEnd.TimedOut,
            Interrupted = end switch
            {
                FollowEnd.ShellLost => await shellLost.ConfigureAwait(false),
                FollowEnd.CtrlC     => "ctrl_c",
                _                   => null,
            },
        };

        TerminalExecuteResult Result(IEnumerable<string> output) =>
            new() { Text = string.Join('\n', output), Shell = ShellName(shell), Approval = approval.ToResponse() };
    }

    private enum FollowEnd { Done, TimedOut, ShellLost, CtrlC }

    /// <summary>
    /// Waits until <paramref name="isDone"/> or the deadline. For a task it also ends when the session's shell goes
    /// away, and carries out <c>task_cancel</c>: Ctrl+C, if that is approved, and then
    /// <see cref="CallCancelledException"/>. The call still has its turn on the session then, so the Ctrl+C can't
    /// reach a later call's command. A Ctrl+C sent beside the task ends it too, once the output has stopped: a shell
    /// drops the rest of the line then, and the marker with it, so there would be nothing left to wait for.
    /// </summary>
    private async Task<FollowEnd> FollowCommandAsync(SessionEntry entry, string command, Func<bool> isDone, DateTime deadline, Task<string> shellLost, McpTask? task, CancellationToken ct)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<ApprovalDecision>? asking = null;
        McpAuditCall? ctrlC = null;
        var ctrlCs = entry.CtrlCs;
        Func<bool>? quietAfterCtrlC = null;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);

                // Read before the checks, so that none of them is older than the approval when Ctrl+C is sent.
                var answered = asking is { IsCompleted: true };
                if (isDone()) return FollowEnd.Done;
                if (task is null) continue;
                if (shellLost.IsCompleted) return FollowEnd.ShellLost;

                if (entry.CtrlCs != ctrlCs)
                {
                    ctrlCs = entry.CtrlCs;
                    quietAfterCtrlC = QuietFor(entry, TimeSpan.FromSeconds(1));
                }
                if (quietAfterCtrlC?.Invoke() == true) return FollowEnd.CtrlC;

                if (!task.CancelRequested) continue;

                if (asking is null)
                {
                    task.Report("Waiting for approval in PolyTerm to send Ctrl+C.");
                    ctrlC = audit.Begin("terminal_send_keys", entry.Session.SessionId.ToString(), entry.Session.Profile.Name, $"{{keys=\\x03, to cancel a task, call {McpAuditCall.Current?.Id}}}");
                    asking = AskForCtrlCAsync(ctrlC);
                }
                else if (answered)
                {
                    try
                    {
                        await asking.ConfigureAwait(false);
                        await entry.Session.Terminal!.SendInputAsync(new byte[] { 0x03 }, ct).ConfigureAwait(false);
                        ctrlC!.End(success: true);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        ctrlC!.End(success: false, ex.Message);
                        task.CancelRefused($"Still running. It couldn't be cancelled: {ex.Message}");
                        asking = null;
                        continue;
                    }

                    // Whether a command heeds Ctrl+C can't be seen, only that its output has stopped.
                    task.Report("Ctrl+C was sent.");
                    var quiet = QuietFor(entry, TimeSpan.FromMilliseconds(500));
                    var until = DateTime.UtcNow + StopTimeout;
                    while (DateTime.UtcNow < until && !isDone() && !quiet() && !shellLost.IsCompleted)
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    throw new CallCancelledException("Cancelled: Ctrl+C was sent to the terminal. Use terminal_read to see what the command had written.");
                }
            }
            return FollowEnd.TimedOut;
        }
        finally
        {
            // Closes a prompt that's still open. Its answer doesn't matter any more.
            await ended.CancelAsync().ConfigureAwait(false);
            _ = asking?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            ctrlC?.End(success: false, "Not sent: PolyTerm had stopped following the command.");
        }

        // Its approval is its own, not the command's.
        async Task<ApprovalDecision> AskForCtrlCAsync(McpAuditCall call)
        {
            McpAuditCall.Current = call;
            return await approvals.CheckAsync(McpAction.TerminalSendKeys, entry, $"Ctrl+C, to stop: {command}", ended.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A check for the command's marker that only searches lines it hasn't searched before, as a task's command can
    /// write a lot for a long time.
    /// </summary>
    private static Func<bool> MarkerArrived(SessionEntry entry, long startLine, string token)
    {
        var searched = startLine;
        return () =>
        {
            var written = entry.Buffer.TotalLinesWritten; // before the lines, so none are missed between the two
            if (written == searched) return false;
            if (ShellSentinel.TryFindMarker(entry.Buffer.GetLinesSince(searched), token, out _, out _, out _)) return true;
            searched = written;
            return false;
        };
    }

    /// <summary>
    /// Identifies the session's shell with <see cref="ShellSentinel.ProbeCommand"/> and caches it on the entry.
    /// <see cref="ShellKind.Unknown"/> if nothing recognisable comes back within 3 seconds.
    /// </summary>
    private static async Task<ShellKind> ProbeShellAsync(SessionEntry entry, CancellationToken ct)
    {
        var token     = ShellSentinel.NewToken();
        var startLine = entry.Buffer.TotalLinesWritten;
        await SendLineAsync(entry, ShellSentinel.ProbeCommand(token), ct).ConfigureAwait(false);

        var deadline = DateTime.UtcNow.AddSeconds(3);
        ShellKind? kind = null;
        while (kind is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
            kind = ShellSentinel.ParseProbe(entry.Buffer.GetLinesSince(startLine), token);
        }

        // Let the next prompt arrive before the command is sent, so it doesn't land mid-redraw.
        if (kind is not null)
        {
            var isQuiet = QuietFor(entry, TimeSpan.FromMilliseconds(150));
            var until   = DateTime.UtcNow.AddSeconds(1);
            while (!isQuiet() && DateTime.UtcNow < until)
                await Task.Delay(50, ct).ConfigureAwait(false);
        }

        entry.Shell = kind ?? ShellKind.Unknown;
        return entry.Shell.Value;
    }

    // "\r", not "\n" - it's what the Enter key sends (TerminalSurface's own key encoding). Unix ptys
    // translate it to a newline (ICRNL) so nothing changes there, but a Windows ConPTY treats "\n"
    // as Ctrl+J: the command text was typed at the prompt and never run. The same goes for the line breaks in a
    // command of several lines, which PowerShell's line editor entered in reverse (issue #941).
    private static ValueTask SendLineAsync(SessionEntry entry, string line, CancellationToken ct)
    {
        var terminal = entry.Session.Terminal!;
        var text = terminal.PastesTextUnchanged ? line : TerminalInput.WithEnters(line);
        return terminal.SendInputAsync(Encoding.UTF8.GetBytes(text + "\r"), ct);
    }

    /// <summary>
    /// A check for whether no output has arrived for <paramref name="quiet"/>, counted from no earlier than now (so
    /// output from before a command was sent can't make it look finished already).
    /// </summary>
    private static Func<bool> QuietFor(SessionEntry entry, TimeSpan quiet)
    {
        var since = DateTimeOffset.UtcNow;
        return () => DateTimeOffset.UtcNow - (entry.Buffer.LastOutputAt > since ? entry.Buffer.LastOutputAt : since) >= quiet;
    }

    private static ShellKind? ParseShellArg(string? value) => value?.ToLowerInvariant() switch
    {
        null or "" or "auto"         => null,
        "none"                       => ShellKind.Unknown,
        "posix" or "bash" or "zsh" or "sh" => ShellKind.Posix,
        "fish"                       => ShellKind.Fish,
        "powershell" or "pwsh"       => ShellKind.PowerShell,
        "cmd"                        => ShellKind.Cmd,
        _ => throw new ArgumentException($"Unknown shell '{value}'. Use auto, posix, fish, powershell, cmd or none."),
    };

    private static string ShellName(ShellKind kind) => kind.ToString().ToLowerInvariant();

    public async Task<object> TerminalSendKeysAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var keys      = @params.GetProperty("keys").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Terminal is null)
            throw new InvalidOperationException("Session has no terminal.");

        var approval = await approvals.CheckAsync(McpAction.TerminalSendKeys, entry, EscapeForDisplay(keys), ct).ConfigureAwait(false);

        await entry.Session.Terminal
            .SendInputAsync(Encoding.UTF8.GetBytes(keys), ct)
            .ConfigureAwait(false);
        entry.NoteKeys(keys);

        return new { ok = true, approval = approval.ToResponse() };
    }

    /// <summary>Renders control characters (e.g. the \x03 in a Ctrl+C send_keys call) as visible escapes for the approval prompt, instead of raw bytes.</summary>
    private static string EscapeForDisplay(string s) =>
        string.Concat(s.Select(c => c < 0x20 || c == 0x7F ? $"\\x{(int)c:x2}" : c.ToString()));
}
