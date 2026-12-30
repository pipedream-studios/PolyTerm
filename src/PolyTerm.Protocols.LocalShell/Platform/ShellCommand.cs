using System.Text;

namespace PolyTerm.Protocols.LocalShell.Platform;

/// <summary>Turns a connection's program and arguments into what each system starts (issue #860).</summary>
internal static class ShellCommand
{
    /// <summary>
    /// The Windows command line: the program, then the arguments as they were typed. The program itself may already have
    /// arguments, as it was the only place for them before; it's quoted only if all of it is the path of a file.
    /// </summary>
    public static string ToCommandLine(string program, string? arguments)
    {
        if (program.Contains(' ') && !program.StartsWith('"') && File.Exists(program))
            program = $"\"{program}\"";
        return string.IsNullOrWhiteSpace(arguments) ? program : $"{program} {arguments.Trim()}";
    }

    /// <summary>
    /// Splits arguments as a Unix shell does: at spaces, except within quotes or after a backslash. Nothing else a shell
    /// does, such as variables and wildcards.
    /// </summary>
    /// <exception cref="FormatException">A quote isn't closed.</exception>
    public static List<string> Split(string? arguments)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var inArgument = false;
        var quote = '\0';
        var text = arguments ?? "";
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';
            if (quote == '\0' && char.IsWhiteSpace(c))
            {
                if (inArgument) result.Add(current.ToString());
                current.Clear();
                inArgument = false;
                continue;
            }

            inArgument = true;
            if (c == quote) quote = '\0';
            else if (quote == '\0' && (c == '\'' || c == '"')) quote = c;
            // Within double quotes a backslash is only special before these.
            else if (c == '\\' && next != '\0' && (quote == '\0' || (quote == '"' && "\"\\$`".Contains(next))))
            {
                current.Append(next);
                i++;
            }
            else current.Append(c);
        }

        if (quote != '\0') throw new FormatException($"The arguments have an opening {quote} without a closing one.");
        if (inArgument) result.Add(current.ToString());
        return result;
    }

    /// <summary>
    /// The full path of the program to start on macOS or Linux, where starting one that isn't there would only end the
    /// session at once. A name without a folder is looked up in <c>PATH</c>.
    /// </summary>
    /// <exception cref="IOException">It isn't there, or isn't a program.</exception>
    public static string FindUnixProgram(string program)
    {
        program = ExpandHome(program);
        if (!program.Contains('/'))
        {
            return (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(':', StringSplitOptions.RemoveEmptyEntries)
                .Select(folder => Path.Combine(folder, program))
                .FirstOrDefault(IsProgram)
                ?? throw new FileNotFoundException($"Couldn't find the program '{program}'. Give its full path in Shell executable.");
        }

        if (!program.StartsWith('/')) return program; // relative to the working directory, which only the new process is in
        if (!File.Exists(program)) throw new FileNotFoundException($"There is no program at '{program}'. Check Shell executable.");
        if (!IsProgram(program))
            throw new IOException($"'{program}' can't be run as a program. If it's a script, make it executable with chmod +x.");
        return program;
    }

    /// <summary>Replaces a <c>~</c> at the start of a path with the home folder.</summary>
    public static string ExpandHome(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + path[1..]
            : path;

    private static bool IsProgram(string path) =>
        !OperatingSystem.IsWindows() && File.Exists(path) &&
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
