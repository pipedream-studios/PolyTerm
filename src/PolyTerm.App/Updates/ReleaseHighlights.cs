using System.Text;

namespace PolyTerm.App.Updates;

/// <summary>Some text in release notes that's all drawn the same way.</summary>
/// <param name="Link">Where it leads, or null. Only ever an <c>https</c> address.</param>
internal sealed record NoteRun(string Text, bool Bold = false, bool Code = false, Uri? Link = null);

internal enum NoteBlockKind
{
    Paragraph,
    Heading,
    Bullet,
    /// <summary>A line of a code block, with its spaces kept.</summary>
    CodeLine,
}

/// <summary>A heading, bullet, paragraph or line of code.</summary>
/// <param name="Depth">How far in a bullet is: 0 for the outermost.</param>
internal sealed record NoteBlock(NoteBlockKind Kind, IReadOnlyList<NoteRun> Runs, int Depth = 0)
{
    /// <summary>Its text without any formatting, for screen readers.</summary>
    public string Text => string.Concat(Runs.Select(run => run.Text));
}

/// <summary>
/// Reads the <c>## Highlights</c> section of a release's notes (issue #687). It knows the Markdown the notes are
/// written in: headings, bullets, bold, code and links. Anything else is shown as it was typed.
/// </summary>
internal static class ReleaseHighlights
{
    // Far more than any release has had. They keep notes that are wrong somehow from filling the window with controls.
    internal const int MaxBlocks = 200;
    internal const int MaxLineLength = 2000;
    private const int MaxDepth = 3;

    /// <summary>The section's contents, without its own heading. Empty when the notes have no such section.</summary>
    public static IReadOnlyList<NoteBlock> Parse(string notes)
    {
        List<NoteBlock> blocks = [];
        // The paragraph or bullet being read, which can go on over several lines.
        var text = new StringBuilder();
        var kind = NoteBlockKind.Paragraph;
        var depth = 0;
        var inSection = false;
        var inCode = false;
        var inComment = false;

        foreach (var rawLine in notes.ReplaceLineEndings("\n").Split('\n'))
        {
            if (blocks.Count >= MaxBlocks) break;
            var line = Clean(rawLine);
            var trimmed = line.Trim();

            if (!inComment && trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                Finish();
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                if (inSection) blocks.Add(new(NoteBlockKind.CodeLine, [new NoteRun(line.TrimEnd(), Code: true)]));
                continue;
            }
            // GitHub doesn't show comments, so nor does this.
            if (inComment || trimmed.StartsWith("<!--", StringComparison.Ordinal))
            {
                Finish();
                inComment = !trimmed.Contains("-->", StringComparison.Ordinal);
                continue;
            }
            if (Heading(trimmed) is var (level, title))
            {
                Finish();
                if (level <= 2)
                {
                    if (inSection) break;
                    inSection = title.StartsWith("Highlights", StringComparison.OrdinalIgnoreCase);
                }
                else if (inSection)
                    blocks.Add(new(NoteBlockKind.Heading, Runs(title)));
                continue;
            }
            if (!inSection) continue;
            if (trimmed.Length == 0)
            {
                Finish();
                continue;
            }
            if (trimmed is ['-' or '*' or '+', ' ', ..])
            {
                Finish();
                kind = NoteBlockKind.Bullet;
                // Two spaces a level, as the notes are written, or a tab.
                var indent = line.TakeWhile(char.IsWhiteSpace).Sum(c => c == '\t' ? 2 : 1);
                depth = Math.Min(indent / 2, MaxDepth);
                trimmed = trimmed[2..].TrimStart();
            }
            if (text.Length > 0) text.Append(' ');
            if (text.Length < MaxLineLength) text.Append(trimmed);
        }
        Finish();
        return blocks.Count > MaxBlocks ? blocks[..MaxBlocks] : blocks;

        void Finish()
        {
            if (text.Length > 0) blocks.Add(new(kind, Runs(text.ToString()), depth));
            text.Clear();
            kind = NoteBlockKind.Paragraph;
            depth = 0;
        }
    }

    /// <summary>Takes out control characters, and the end of a line that's too long.</summary>
    private static string Clean(string line)
    {
        if (line.Length > MaxLineLength) line = line[..MaxLineLength] + "…";
        return line.Any(c => char.IsControl(c) && c != '\t')
            ? string.Concat(line.Where(c => !char.IsControl(c) || c == '\t'))
            : line;
    }

    private static (int Level, string Title)? Heading(string line)
    {
        var level = line.TakeWhile(c => c == '#').Count();
        return level is >= 1 and <= 6 && line.Length > level && line[level] == ' '
            ? (level, line[level..].Trim().TrimEnd('#').TrimEnd())
            : null;
    }

    internal static IReadOnlyList<NoteRun> Runs(string text)
    {
        var runs = new List<NoteRun>();
        AddRuns(runs, text, bold: false, link: null);
        return runs;
    }

    private static void AddRuns(List<NoteRun> runs, string text, bool bold, Uri? link)
    {
        var plain = new StringBuilder();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\\' && i + 1 < text.Length && char.IsAscii(text[i + 1])
                && (char.IsPunctuation(text[i + 1]) || char.IsSymbol(text[i + 1])))
            {
                plain.Append(text[i + 1]);
                i += 2;
            }
            else if (text[i] == '`' && text.IndexOf('`', i + 1) is var tick && tick > i + 1)
            {
                Flush();
                runs.Add(new(text[(i + 1)..tick], bold, Code: true, link));
                i = tick + 1;
            }
            else if (!bold && At("**") && text.IndexOf("**", i + 2, StringComparison.Ordinal) is var end && end > i + 2)
            {
                Flush();
                AddRuns(runs, text[(i + 2)..end], bold: true, link);
                i = end + 2;
            }
            else if (link is null && (text[i] == '[' || At("![")) && ReadLink(text, text[i] == '!' ? i + 1 : i) is var (label, target, after))
            {
                Flush();
                // An address that can't be opened leaves just the words. So does an image, whose words describe it.
                AddRuns(runs, label, bold, text[i] == '!' ? null : target);
                i = after;
            }
            else
                plain.Append(text[i++]);
        }
        Flush();

        bool At(string marker) => string.CompareOrdinal(text, i, marker, 0, marker.Length) == 0;

        void Flush()
        {
            if (plain.Length > 0) runs.Add(new(plain.ToString(), bold, Link: link));
            plain.Clear();
        }
    }

    /// <summary>Reads <c>[label](address)</c> from <paramref name="start"/>. Null if that isn't there.</summary>
    private static (string Label, Uri? Target, int After)? ReadLink(string text, int start)
    {
        var middle = text.IndexOf("](", start, StringComparison.Ordinal);
        if (middle <= start + 1) return null;

        // An address can have brackets in it, as long as they're in pairs.
        var open = 1;
        for (var i = middle + 2; i < text.Length; i++)
        {
            open += text[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (open > 0) continue;
            // A title can follow the address.
            var address = text[(middle + 2)..i].Trim().Split(' ')[0];
            return (text[(start + 1)..middle], SafeLink(address), i + 1);
        }
        return null;
    }

    /// <summary>The address if it's one PolyTerm may open: <c>https</c>, with no user name to dress it up as another site.</summary>
    private static Uri? SafeLink(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0
            ? uri
            : null;
}
