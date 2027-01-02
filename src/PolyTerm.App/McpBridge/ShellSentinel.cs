using System.Text.RegularExpressions;

namespace PolyTerm.App.McpBridge;

/// <summary>The shell family behind a terminal session, as far as <c>terminal_execute</c> needs to know it.</summary>
public enum ShellKind
{
    /// <summary>Not a recognised shell (a router CLI, a REPL, csh...) - fall back to waiting for output to settle.</summary>
    Unknown,
    /// <summary>bash, zsh, sh/dash, ksh.</summary>
    Posix,
    Fish,
    PowerShell,
    Cmd,
}

/// <summary>A command with its completion marker appended, plus the appended part on its own so it can be
/// removed from the echoed command line before output is returned. <paramref name="Opening"/> is what was put in
/// front of the command, if anything, with the start of its first line to recognise it by.</summary>
internal sealed record WrappedCommand(string Text, string Suffix, (string Added, string Before)? Opening = null);

/// <summary>
/// How <c>terminal_execute</c> knows a command has finished, and with what exit code. Waiting for output to
/// go quiet returns early from anything that pauses (<c>sleep 2</c>, a slow build step) and can't report an
/// exit code, so the command is sent with a marker appended - <c>; echo "__PT_&lt;token&gt;_$?__"</c> for a
/// POSIX shell - and the call completes when that marker's output line arrives. The marker's syntax depends
/// on the shell (fish has no <c>$?</c> and rejects the whole line if it sees one), so each session's shell is
/// identified first with <see cref="ProbeCommand"/>.
/// <para>
/// The echoed command line contains the marker's <em>source</em> (<c>$?</c>, <c>%^ERRORLEVEL%</c>...) rather
/// than digits, so it never matches <see cref="TryFindMarker"/>.
/// </para>
/// </summary>
internal static class ShellSentinel
{
    public static string NewToken() => Guid.NewGuid().ToString("N")[..8];

    /// <summary>
    /// One line that's valid and harmless in every supported shell, printing something different in each:
    /// bash/zsh <c>__PT_SH_tok_/</c>, fish <c>__PT_SH_tok_3.7.1/</c> (<c>$FISH_VERSION</c> is set), PowerShell
    /// <c>__PT_SH_tok_/System.Management...</c> (<c>$PSVersionTable</c>), cmd the quoted text verbatim.
    /// </summary>
    public static string ProbeCommand(string token) => $"echo \"__PT_SH_{token}_$FISH_VERSION/$PSVersionTable\"";

    /// <summary>Finds <see cref="ProbeCommand"/>'s output in <paramref name="lines"/>; null until it has arrived.</summary>
    public static ShellKind? ParseProbe(IEnumerable<string> lines, string token)
    {
        var prefix = $"__PT_SH_{token}_";
        foreach (var raw in lines)
        {
            // The output line starts with the marker; the echoed command line has a prompt and "echo " first.
            var line = raw.Trim();
            if (line.StartsWith('"' + prefix, StringComparison.Ordinal))
                return ShellKind.Cmd; // cmd's echo prints the quotes and leaves the variables unexpanded
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            var rest  = line[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0) return ShellKind.Unknown;
            if (rest[(slash + 1)..].Length > 0) return ShellKind.PowerShell;
            return slash > 0 ? ShellKind.Fish : ShellKind.Posix;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="command"/> with a marker that prints <c>__PT_&lt;token&gt;_&lt;exit code&gt;__</c> once it
    /// finishes. Appended on the same line, so a command that reads stdin doesn't get the marker as input.
    /// A command that ends with a comment or a heredoc would swallow it, so that goes in a block of the shell's first,
    /// which runs in the same shell and leaves the exit code as it is (issue #943).
    /// PowerShell reports 0 if <c>$?</c> is true, else <c>$LASTEXITCODE</c> (a native command's code), else 1.
    /// </summary>
    public static WrappedCommand Wrap(string command, ShellKind kind, string token)
    {
        var cmd = command.TrimEnd();
        if (BlockFor(kind) is var (open, close) && EndSwallowsMarker(cmd, kind))
        {
            // An empty block is an error in bash, and ":" does nothing.
            if (kind == ShellKind.Posix && cmd.Split('\n').All(l => l.TrimStart() is "" or ['#', ..])) open += ":; ";

            // On a line of its own, so that the block's end isn't swallowed instead.
            var marker = close + Wrap("", kind, token).Suffix;
            var start = cmd.Split('\r', '\n')[0];
            return new WrappedCommand($"{open}{cmd}\n{marker}", marker, (open, start[..Math.Min(start.Length, 20)]));
        }

        string suffix;
        switch (kind)
        {
            case ShellKind.Posix:
                cmd    = TrimTrailingSemicolons(cmd);
                suffix = $"{Separator(cmd)}echo \"__PT_{token}_$?__\"";
                break;
            case ShellKind.Fish:
                cmd    = TrimTrailingSemicolons(cmd);
                suffix = $"{Separator(cmd)}echo \"__PT_{token}_\"$status\"__\"";
                break;
            case ShellKind.PowerShell:
                cmd    = TrimTrailingSemicolons(cmd);
                suffix = $"; \"__PT_{token}_$(if($?){{0}}elseif($LASTEXITCODE){{$LASTEXITCODE}}else{{1}})__\"";
                break;
            case ShellKind.Cmd:
                // %ERRORLEVEL% would expand when the line is parsed, before the command runs; "call" plus the
                // caret defers it to when the echo itself runs.
                suffix = $" & call echo __PT_{token}_%^ERRORLEVEL%__";
                break;
            default:
                return new WrappedCommand(command, "");
        }
        return new WrappedCommand(cmd + suffix, suffix);
    }

    private static (string Open, string Close)? BlockFor(ShellKind kind) => kind switch
    {
        ShellKind.Posix      => ("{ ", "}"),
        ShellKind.Fish       => ("begin; ", "end"),
        ShellKind.PowerShell => ("if($true){ ", "}"),
        _                    => null,  // cmd has neither heredocs nor comments at the end of a line, apart from "& rem"
    };

    /// <summary>
    /// Whether text added to the last line might end up in a comment, or keep a heredoc from ending. Not exact, as it
    /// doesn't follow quotes: a block around a command that didn't need one makes no difference.
    /// </summary>
    private static bool EndSwallowsMarker(string cmd, ShellKind kind)
    {
        var last = cmd[(cmd.LastIndexOfAny(['\r', '\n']) + 1)..];
        return Comment.IsMatch(last)
            || (kind == ShellKind.Posix && last.Length < cmd.Length
                && Heredoc.Matches(cmd).Any(m => m.Groups["end"].Value == last.TrimStart('\t')));
    }

    private static readonly Regex Comment = new(@"(^|[\s;&|()}])#", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // <<EOF, <<-EOF, << 'EOF', <<"EOF" and <<\EOF
    private static readonly Regex Heredoc = new(@"<<-?[ \t]*[\\'""]?(?<end>[^\s'""\\<>|&;()]+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Looks for the marker in <paramref name="lines"/>. <paramref name="markerLine"/> is its line's index and
    /// <paramref name="before"/> any text on that line ahead of it (output that didn't end in a newline).
    /// </summary>
    public static bool TryFindMarker(IReadOnlyList<string> lines, string token, out int exitCode, out int markerLine, out string before)
    {
        var pattern = MarkerPattern(token);
        for (var i = 0; i < lines.Count; i++)
        {
            var m = pattern.Match(lines[i]);
            // A number that doesn't fit isn't an exit code, so the command itself printed it.
            if (!m.Success || !int.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.AllowLeadingSign,
                    System.Globalization.CultureInfo.InvariantCulture, out exitCode)) continue;
            markerLine = i;
            before     = lines[i][..m.Index];
            return true;
        }
        exitCode = 0;
        markerLine = -1;
        before = "";
        return false;
    }

    /// <summary>
    /// The command's output as the caller should see it: lines up to the marker, with the marker removed and the
    /// appended marker cut from the echoed command line so it reads as the command that was
    /// asked for, as is what was put in front of it. Cuts from wherever the marker's token appears, not just an exact copy of the suffix: PowerShell
    /// (PSReadLine over ConPTY) redraws the line it's editing, leaving partial copies cut off at the terminal width,
    /// and its error messages quote the failing line.
    /// </summary>
    public static IEnumerable<string> CleanOutput(IReadOnlyList<string> lines, int markerLine, string before, WrappedCommand sent, string token)
    {
        for (var i = 0; i < markerLine; i++)
            yield return StripAdded(lines[i], sent, token);
        if (before.Trim().Length > 0)
            yield return before;
    }

    /// <summary><paramref name="line"/> without anything that <see cref="Wrap"/> added to the command.</summary>
    public static string StripAdded(string line, WrappedCommand sent, string token)
    {
        if (sent.Opening is var (added, before))
            line = line.Replace(added + before, before, StringComparison.Ordinal);
        return StripSuffix(line, sent.Suffix, token);
    }

    /// <summary>
    /// <paramref name="line"/> without the marker suffix: from the token onward, plus whatever of the suffix comes
    /// before the token (<c>; echo "</c>, <c> &amp; call echo </c>...).
    /// </summary>
    private static string StripSuffix(string line, string suffix, string token)
    {
        var at = line.IndexOf($"__PT_{token}_", StringComparison.Ordinal);
        if (at < 0 || suffix.Length == 0) return line;

        var lead = suffix[..suffix.IndexOf("__PT_", StringComparison.Ordinal)];
        var kept = line[..at];
        return kept.EndsWith(lead, StringComparison.Ordinal) ? kept[..^lead.Length] : kept.TrimEnd();
    }

    /// <summary>
    /// Whether <paramref name="command"/> starts an interactive shell or session, or leaves the current one -
    /// <c>powershell</c>, <c>bash</c>, <c>ssh host</c>, <c>sudo -i</c>, <c>su</c>, <c>docker exec -it</c>,
    /// <c>exit</c>... A marker appended to it would only run once that inner session ended, and the shell
    /// afterwards may not be the one probed, so such commands are sent unmarked and the cached shell is reset.
    /// Commands that just run something (<c>bash build.sh</c>, <c>ssh host uptime</c>, <c>sudo apt update</c>)
    /// keep the marker.
    /// </summary>
    public static bool SwitchesShell(string command)
    {
        var words = command.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        var first = Path.GetFileNameWithoutExtension(words[0].Replace('\\', '/')).ToLowerInvariant();
        var rest  = words.Skip(1).Select(w => w.ToLowerInvariant()).ToArray();

        return first switch
        {
            "exit" or "logout" or "su" or "tmux" or "screen" => true,
            "bash" or "sh" or "zsh" or "fish" or "dash" or "ksh" or "nu" => rest.All(w => w.StartsWith('-')) && !rest.Contains("-c"),
            "pwsh" or "powershell" => !rest.Any(w => w is "-c" or "-command" or "-file" or "-f" or "-encodedcommand" or "-e"),
            "cmd" => !rest.Any(w => w is "/c" or "/k" || w.StartsWith("/c ", StringComparison.Ordinal)),
            "wsl" => rest.Length == 0 || rest.All(w => w.StartsWith('-')),
            "ssh" or "mosh" or "telnet" => Positionals(words[1..], SshValueFlags).Count() <= 1, // flags are case-sensitive
            "sudo" or "doas" => rest.Length > 0 && (rest[0] is "-i" or "-s" or "su" || SwitchesShell(string.Join(' ', words.Skip(1)))),
            "docker" or "podman" or "kubectl" => rest.Contains("exec") && rest.Any(w => w is "-it" or "-ti" or "-i" or "--interactive"),
            _ => false,
        };
    }

    // ssh options that take a value, so "ssh -p 2222 host" counts one positional argument (the host), not two.
    private static readonly HashSet<string> SshValueFlags =
        ["-B", "-b", "-c", "-D", "-E", "-e", "-F", "-I", "-i", "-J", "-L", "-l", "-m", "-O", "-o", "-p", "-Q", "-R", "-S", "-W", "-w"];

    private static IEnumerable<string> Positionals(string[] args, HashSet<string> valueFlags)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith('-')) { yield return args[i]; continue; }
            if (valueFlags.Contains(args[i])) i++;
        }
    }

    // "cmd &; echo" is a syntax error in bash, so a backgrounded command is followed with a space instead.
    private static string Separator(string cmd) =>
        cmd.EndsWith('&') && !cmd.EndsWith("&&", StringComparison.Ordinal) ? " " : "; ";

    // "ls;; echo" is a syntax error too.
    private static string TrimTrailingSemicolons(string cmd) => cmd.TrimEnd(';').TrimEnd();

    private static Regex MarkerPattern(string token) => new($"__PT_{Regex.Escape(token)}_(-?\\d+)__", RegexOptions.CultureInvariant);
}
