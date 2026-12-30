using System.Buffers;
using System.Globalization;
using System.Text;

namespace PolyTerm.Terminal;

/// <summary>What a program says it is doing (OSC 7501). In the order they matter to someone glancing at the tab.</summary>
public enum ProgramState { None, Idle, Done, Working, Error, Blocked }

/// <summary>One program status report. <see cref="Message"/> is untrusted text, already stripped of invisible characters.</summary>
public sealed record ProgramStatus(ProgramState State, string? Kind = null, int? Progress = null, string? App = null,
    string? Title = null, string? Message = null)
{
    public static readonly ProgramStatus None = new(ProgramState.None);
}

/// <summary>
/// The status records of one terminal: the program status protocol, OSC 7501 revision 0.4 (issue #863), with OSC 9;4
/// progress mapped to the root record. Every limit in the protocol's limits is checked before a record is touched.
/// </summary>
internal sealed class ProgramStatusRecords
{
    internal const int MaxRecords = 64, MaxBody = 4096, MaxKey = 16, MaxMessage = 2732, MaxTitle = 256, MaxName = 32, MaxId = 128, MaxDepth = 8;

    private static readonly UTF8Encoding s_utf8 = new(false, throwOnInvalidBytes: true);
    private static readonly SearchValues<char> s_value =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.,+/=-");
    private static readonly SearchValues<char> s_name =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_.+-");

    // The root record's ID is "". Oldest update first, so the first is the one to drop.
    private readonly List<(string Id, ProgramStatus Status)> _records = [];
    private bool _reported; // OSC 9;4 is ignored after the first OSC 7501 report, until a full reset

    /// <summary>The record to show: the one that most needs the user, and of those the latest.</summary>
    public ProgramStatus Current { get; private set; } = ProgramStatus.None;

    /// <summary>Takes the body of an OSC 7501 report. False if nothing changed that shows.</summary>
    public bool Report(string body)
    {
        if (body.Length > MaxBody) return false;
        string? state = null, id = null, kind = null, progress = null, app = null, title = null, msg = null;
        foreach (var range in body.AsSpan().Split(':'))
        {
            var pair = body.AsSpan(range);
            var eq = pair.IndexOf('=');
            if (eq < 0) continue;
            var key = pair[..eq].Trim();
            var value = pair[(eq + 1)..].Trim();
            if (key.Length > MaxKey) return false;
            if (key.IsEmpty || value.ContainsAnyExcept(s_value)) continue;
            switch (key)
            {
                case "state":    state    = value.ToString(); break;
                case "id":       id       = value.ToString(); break;
                case "kind":     kind     = value.ToString(); break;
                case "progress": progress = value.ToString(); break;
                case "app":      app      = value.ToString(); break;
                case "title":    title    = value.ToString(); break;
                case "msg":      msg      = value.ToString(); break;
            }
        }

        if (id is not null && !IsId(id)) return false;
        if (app is { Length: > MaxName }) return false;
        if (app is "" || app.AsSpan().ContainsAnyExcept(s_name)) app = null;
        if (!Text(title, MaxTitle, out title) || !Text(msg, MaxMessage, out msg)) return false;

        if (state == "clear") { _reported = true; Clear(id); return Update(); }
        var parsed = state switch
        {
            "idle" => ProgramState.Idle, "working" => ProgramState.Working, "done" => ProgramState.Done,
            "blocked" => ProgramState.Blocked, "error" => ProgramState.Error, _ => ProgramState.None,
        };
        if (parsed == ProgramState.None) return false;
        Set(id ?? "", new ProgramStatus(parsed,
            parsed == ProgramState.Blocked && kind is "permission" or "question" or "auth" ? kind : null,
            parsed is ProgramState.Working or ProgramState.Blocked
                && int.TryParse(progress, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p <= 100 ? p : null,
            app, title, msg));
        _reported = true;
        return Update();
    }

    /// <summary>Takes the part of an OSC 9 after "4;", as "state;percent". A program's own OSC 7501 report wins over it.</summary>
    public bool Progress(string body)
    {
        var parts = body.Split(';');
        if (_reported) return false;
        int? percent = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p <= 100 ? p : null;
        switch (parts[0])
        {
            case "0": _records.Clear(); return Update();
            case "1" or "4": Set("", new ProgramStatus(ProgramState.Working, Progress: percent)); break;
            case "2": Set("", new ProgramStatus(ProgramState.Error)); break;
            case "3": Set("", new ProgramStatus(ProgramState.Working)); break;
            default: return false;
        }
        return Update();
    }

    /// <summary>The program that reported has gone (a new shell prompt, OSC 133;A): only what it finished stays.</summary>
    public bool ProgramEnded()
    {
        _records.RemoveAll(r => r.Status.State is not (ProgramState.Done or ProgramState.Error));
        return Update();
    }

    public bool ClearAll() { _records.Clear(); return Update(); }

    public bool Reset() { _records.Clear(); _reported = false; return Update(); }

    private void Clear(string? id)
    {
        if (id is null) { _records.Clear(); return; }
        _records.RemoveAll(r => r.Id == id || r.Id.StartsWith(id + "/", StringComparison.Ordinal));
    }

    private void Set(string id, ProgramStatus status)
    {
        _records.RemoveAll(r => r.Id == id);
        if (_records.Count >= MaxRecords) _records.RemoveAt(0);
        _records.Add((id, status));
    }

    private bool Update()
    {
        var best = ProgramStatus.None;
        foreach (var (_, status) in _records)
            if (status.State >= best.State) best = status;
        if (best == Current) return false;
        Current = best;
        return true;
    }

    private static bool IsId(string id)
    {
        if (id.Length is 0 or > MaxId) return false;
        var segments = id.Split('/');
        return segments.Length <= MaxDepth
            && segments.All(s => s.Length is > 0 and <= MaxName && !s.AsSpan().ContainsAnyExcept(s_name));
    }

    // False if the report has to be discarded: too long, not base64, not UTF-8, or with a control character in it.
    private static bool Text(string? encoded, int max, out string? text)
    {
        text = null;
        if (encoded is null) return true;
        if (encoded.Length > max) return false;
        encoded = encoded.TrimEnd('=');
        try { text = s_utf8.GetString(Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='))); }
        catch (Exception e) when (e is FormatException or DecoderFallbackException) { return false; }
        if (text.Any(char.IsControl)) return false;
        // Direction overrides, zero-width characters and the like could make the tooltip read as something else.
        text = string.Concat(text.EnumerateRunes().Where(r => Rune.GetUnicodeCategory(r) is not
            (UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)));
        if (string.IsNullOrWhiteSpace(text)) text = null;
        return true;
    }
}
