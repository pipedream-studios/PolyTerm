using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// What the audit log says about a call's parameters: all of them, with only what seems to be a secret replaced by the
/// reason it was (issue #831). A secret is found because the agent listed it in <c>secrets</c>, because PolyTerm logged in
/// with it, because it answers a password prompt, by its form, or because it was hidden before in the same session.
/// Hiding more than the secret isn't acceptable, so a call that marks a whole command isn't run. Nor is one whose marked
/// value isn't in it: that secret is there in another form, such as with quotes escaped, and would be logged.
/// </summary>
internal sealed class McpCallSecrets
{
    /// <summary>The most file content to log as text.</summary>
    internal const int MaxContentBytes = 64 * 1024;
    private const int MaxMarkedLength = 1024;

    private const string Marked   = "marked by agent";
    private const string Known    = "a password PolyTerm uses";
    private const string Prompted = "typed at a password prompt";
    private const string Formed   = "looks like a secret";
    private const string Before   = "hidden earlier in this session";

    private readonly KnownSecrets _known;
    private readonly KnownSecrets? _session;
    private readonly List<string> _marked = [];
    private readonly HashSet<string> _foundHere = [];

    /// <summary>Why the call mustn't run, for the agent. Null if it may.</summary>
    public string? Problem { get; }

    /// <summary>The parameters as the log has them, as <c>{name=value, …}</c>.</summary>
    public string Detail { get; }

    /// <param name="method">The tool called.</param>
    /// <param name="params">What it was called with.</param>
    /// <param name="known">The passwords PolyTerm has logged in with.</param>
    /// <param name="entry">The session the call is for, if it's open.</param>
    public McpCallSecrets(string method, JsonElement @params, KnownSecrets known, SessionEntry? entry)
    {
        _known = known;
        _session = entry?.HiddenInLog;
        if (@params.ValueKind != JsonValueKind.Object)
        {
            Detail = "{}";
            return;
        }

        // connection_create takes no secrets, and says so itself.
        Problem = method == "connection_create" ? null : ReadMarked(@params);

        if (Problem is null)
        {
            foreach (var value in _marked) _session?.Add(value);
            if (method == "terminal_send_keys" && McpSecretForms.IsPasswordPrompt(entry?.Buffer.PromptLine)
                && @params.TryGetProperty("keys", out var keys) && Text(keys) is { } typed && Answer(typed) is { Length: > 0 } answer)
            {
                _answer = answer;
                _session?.Add(answer);
            }
        }

        Detail = "{" + string.Join(", ", @params.EnumerateObject().Select(p => $"{p.Name}={Describe(method, p)}")) + "}";
    }

    private readonly string? _answer;

    /// <summary>A text about the call, such as its error, without the secrets.</summary>
    public string Hide(string text)
    {
        var found = new List<(int Start, int End, int Rank, string Why)>();
        foreach (var value in _marked) AddAll(value, 0, Marked);
        foreach (var (start, length) in _known.Find(text)) found.Add((start, start + length, 1, Known));
        if (_answer is not null) AddAll(_answer, 2, Prompted);
        foreach (var (start, length) in McpSecretForms.Find(text))
        {
            found.Add((start, start + length, 3, Formed));
            _foundHere.Add(text.Substring(start, length));
        }
        foreach (var value in _foundHere.Where(IsDistinctive)) AddAll(value, 3, Formed);
        if (_session is not null)
            foreach (var (start, length) in _session.Find(text)) found.Add((start, start + length, 4, Before));

        if (found.Count == 0) return text;

        var result = new StringBuilder();
        var at = 0;
        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (var i = 0; i < found.Count;)
        {
            var (start, end, rank, why) = found[i];
            for (i++; i < found.Count && found[i].Start < end; i++)
            {
                end = Math.Max(end, found[i].End);
                if (found[i].Rank < rank) (rank, why) = (found[i].Rank, found[i].Why);
            }
            result.Append(text, at, start - at).Append("<hidden: ").Append(why).Append('>');
            at = end;
        }
        result.Append(text, at, text.Length - at);

        // Only now, or it would be found as hidden earlier.
        foreach (var value in _foundHere.Where(IsDistinctive)) _session?.Add(value);
        return result.ToString();

        void AddAll(string value, int rank, string why)
        {
            for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
                found.Add((i, i + value.Length, rank, why));
        }
    }

    /// <summary>Whether a value that only looks like a secret may be hidden elsewhere too: it could be an ordinary word.</summary>
    private static bool IsDistinctive(string value) => value.Length >= 8 && value.Any(char.IsAsciiDigit);

    private string Describe(string method, JsonProperty p)
    {
        if (method == "connection_create" && !NewConnectionDraft.Accepts(p.Name))
            return "<refused, not logged>";
        if (p.Name == "secrets")
            return $"<{_marked.Count} marked by agent>";

        if (p.Value.ValueKind != JsonValueKind.String)
            return Problem is null || p.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) ? Hide(p.Value.ToString()) : "<not logged>";
        if (Text(p.Value) is not { } text)
            return "<not valid text>";

        // polyterm attach: a person typing, one key at a time, so a password in it can't be told apart.
        if (method == "attach_send_input" && p.Name == "data")
            return $"<typed by the user, {text.Length} chars>";
        if (method == "attach_framebuffer_send_key" && p.Name == "keysym")
            return "<typed by the user>";

        // Enough to follow one task through the log, but not to fetch its result.
        if (p.Name == "task_id" && text.Length > 8)
            return $"{text[..8]}...";
        if (p.Name is "session_id" or "id" && Guid.TryParse(text, out _))
            return text;

        // The secret is in there somewhere. Nothing was done, so there's nothing to account for.
        if (Problem is not null)
            return $"<not logged, {text.Length} chars: the secrets are marked wrongly>";

        if (method == "sftp_write" && p.Name == "content" && Encoding.UTF8.GetByteCount(text) > MaxContentBytes)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return string.Create(CultureInfo.InvariantCulture, $"<{bytes.Length} bytes, SHA-256 {Convert.ToHexStringLower(SHA256.HashData(bytes))}>");
        }
        return Hide(text);
    }

    // ── What the agent marked ───────────────────────────────────────────────

    /// <summary>Reads <c>secrets</c>. Returns what's wrong with it, without repeating a value.</summary>
    private string? ReadMarked(JsonElement @params)
    {
        if (!@params.TryGetProperty("secrets", out var secrets) || secrets.ValueKind == JsonValueKind.Null) return null;

        if (!TryReadList(secrets, _marked))
            return "'secrets' has to be a list of strings. Nothing was sent.";
        if (_marked.Count == 0) return null;

        var texts = @params.EnumerateObject().Where(p => p.Name is not ("secrets" or "session_id" or "id"))
            .Select(p => (p.Name, Text: Text(p.Value))).Where(p => p.Text is not null).ToList();

        foreach (var value in _marked)
        {
            if (!texts.Any(t => t.Text!.Contains(value, StringComparison.Ordinal)))
                return "A value in 'secrets' isn't in this call exactly as given, so it couldn't be left out of the log. " +
                       "Nothing was sent. List it as it's written in the call, with any quoting or escaping.";
            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0 && !McpSecretForms.Find(value).Any())
                return "A value in 'secrets' has to be on one line. Nothing was sent. List the secret part of each line on its own.";
            if (value.Length > MaxMarkedLength && !McpSecretForms.Find(value).Any())
                return $"A value in 'secrets' can't be longer than {MaxMarkedLength} characters. Nothing was sent. List only the secret itself.";
        }

        foreach (var (name, text) in texts.Where(t => t.Name is "command" or "script" or "url" or "path" or "source" or "destination"))
            if (NothingLeft(text!))
                return $"The whole {name} can't be marked as secret, only the secret in it. Nothing was sent.";
        return null;
    }

    private bool NothingLeft(string text)
    {
        var hidden = new bool[text.Length];
        foreach (var value in _marked)
            for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + 1, StringComparison.Ordinal))
                Array.Fill(hidden, true, i, value.Length);
        return hidden.Contains(true) && !text.Where((c, i) => !hidden[i] && char.IsLetterOrDigit(c)).Any();
    }

    /// <summary>A list, or what agents also send for one: the value alone, or the list as a string.</summary>
    private static bool TryReadList(JsonElement secrets, List<string> values)
    {
        if (secrets.ValueKind == JsonValueKind.String)
        {
            if (Text(secrets) is not { } text) return false;
            if (text.StartsWith('['))
            {
                try
                {
                    using var list = JsonDocument.Parse(text);
                    return TryReadList(list.RootElement.Clone(), values);
                }
                catch (JsonException) { /* a secret that starts with a bracket */ }
            }
            AddValue(text);
            return true;
        }

        if (secrets.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in secrets.EnumerateArray())
        {
            if (Text(item) is not { } text) return false;
            AddValue(text);
        }
        return true;

        void AddValue(string text)
        {
            // Enter isn't part of a password.
            if (text.Trim('\r', '\n') is var value && !string.IsNullOrWhiteSpace(value)) values.Add(value);
        }
    }

    /// <summary>What's typed before the first control character. Ctrl+C first leaves the prompt, so what follows is no answer.</summary>
    private static string Answer(string keys) => string.Concat(keys.TakeWhile(c => !char.IsControl(c)));

    private static string? Text(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; } // half of a surrogate pair
    }
}
