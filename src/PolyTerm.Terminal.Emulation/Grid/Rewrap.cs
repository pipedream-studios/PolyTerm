namespace PolyTerm.Terminal;

/// <summary>
/// A place in the terminal's text. <paramref name="Line"/> counts from the oldest scrollback line, and carries on into
/// the screen: the screen's first row is the scrollback's line count.
/// </summary>
public readonly record struct TerminalPosition(int Line, int Col);

/// <summary>
/// One row of text: part of an array that the rows of one line can share, and that never changes. When
/// <paramref name="Wrapped"/>, the line carries on in the next row, and every cell belongs to it.
/// </summary>
internal readonly record struct TextRow(Cell[] Source, int Start, int Length, bool Wrapped)
{
    public TextRow(Cell[] cells, bool wrapped) : this(cells, 0, cells.Length, wrapped) { }

    public ReadOnlySpan<Cell> Cells => Source.AsSpan(Start, Length);

    public Cell[] ToArray() => Length == Source.Length ? Source : Cells.ToArray();
}

/// <summary>Joins the rows of lines that wrapped by themselves and wraps them again at another width (issue #882).</summary>
internal static class Rewrap
{
    /// <param name="rows">All the text, oldest first.</param>
    /// <param name="cols">The new width.</param>
    /// <param name="positions">
    /// Moved along with their characters. The first is the cursor: blanks before it count as text, and a column equal to
    /// <paramref name="cols"/> means it waits behind a full row. The others may end up past the last column, when they
    /// were past the end of their line.
    /// </param>
    /// <param name="separateAt">A row that is never joined to the one before it, or -1.</param>
    public static List<TextRow> Run(List<TextRow> rows, int cols, Span<TerminalPosition> positions, int separateAt)
    {
        var from = positions.ToArray();
        var result = new List<TextRow>(rows.Count);

        for (int first = 0, next; first < rows.Count; first = next)
        {
            next = first + 1;
            while (next < rows.Count && next != separateAt && rows[next - 1].Wrapped) next++;

            // Most lines fit, before and after: keep them as they are.
            var cursorHere = from[0].Line >= first && from[0].Line < next;
            if (next == first + 1 && rows[first].Length <= cols && !cursorHere)
            {
                for (var p = 0; p < from.Length; p++)
                    if (from[p].Line == first) positions[p] = from[p] with { Line = result.Count };
                result.Add(rows[first]);
                continue;
            }

            var before = 0;
            for (var r = first; r < next; r++)
            {
                for (var p = 0; p < from.Length; p++)
                    if (from[p].Line == r)
                        // Line is set further down; until then Col is the place in the whole line.
                        positions[p] = new(-1, before + (r < next - 1 ? Math.Min(from[p].Col, rows[r].Length) : from[p].Col));
                before += rows[r].Length;
            }

            var whole = Join(rows, first, next, atLeast: cursorHere ? positions[0].Col : 0);
            var line = whole.Cells;

            // What a program erased in a colour isn't text, so it never makes a line wrap.
            var length = line.Length;
            while (length > 0 && line[length - 1] is { Codepoint: 0, IsContinuation: false }) length--;
            if (cursorHere) length = Math.Max(length, positions[0].Col);

            for (int start = 0, end; ; start = end)
            {
                var last = length - start <= cols;
                end = last ? Math.Min(line.Length, start + cols) : start + cols;
                // A wide character goes to the next row whole, unless no row can hold one.
                if (!last && cols > 1 && line[end].IsContinuation && line[end - 1].IsWide) end--;

                for (var p = 0; p < from.Length; p++)
                    if (from[p].Line >= first && from[p].Line < next && positions[p].Line < 0 && (last || positions[p].Col < end))
                        positions[p] = new(result.Count, positions[p].Col - start);

                result.Add(new TextRow(whole.Source, whole.Start + start, end - start, !last || rows[next - 1].Wrapped));
                if (last) break;
            }
        }
        return result;
    }

    /// <summary>
    /// The whole line in one array, with blanks added up to <paramref name="atLeast"/> cells. A line that was wrapped here
    /// before already is, so dragging the window's edge copies nothing.
    /// </summary>
    private static TextRow Join(List<TextRow> rows, int first, int next, int atLeast)
    {
        var length = 0;
        var together = true;
        for (var r = first; r < next; r++)
        {
            together &= rows[r].Source == rows[first].Source && rows[r].Start == rows[first].Start + length;
            length += rows[r].Length;
        }
        if (together && length >= atLeast) return rows[first] with { Length = length };

        var line = new Cell[Math.Max(length, atLeast)];
        var at = 0;
        for (var r = first; r < next; r++)
        {
            rows[r].Cells.CopyTo(line.AsSpan(at));
            at += rows[r].Length;
        }
        line.AsSpan(at).Fill(Cell.Empty);
        return new TextRow(line, false);
    }
}
