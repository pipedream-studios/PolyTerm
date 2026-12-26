using System.Text.Json;
using System.Text.RegularExpressions;
using PolyTerm.Engine;

namespace PolyTerm.App.McpBridge;

/// <summary>
/// Runs a script in a web tab for <c>webview_invoke_script</c>, giving the same JSON result whichever browser
/// control shows the page (issue #750). Left to themselves they differ: WebView2 returns JSON and null for a
/// script that threw, WKWebView a plain string or JSON for an object, WebKitGTK a plain string with an object as
/// <c>[object Object]</c>. So the page itself turns the result, or the error, into JSON.
/// <para/>
/// The script is put into the wrapper as code. <c>eval</c> and <c>new Function</c> would be simpler, but a page's
/// Content-Security-Policy can block them, and pages worth logging in to often do.
/// </summary>
internal static partial class WebScript
{
    // In front of every result, to tell one from a browser's own null or empty string, and JSON from a plain string.
    private const char Mark = '=';

    // The client's side of the pipe reads at most 64 levels, and the response puts the result a few levels in.
    private static readonly JsonDocumentOptions s_resultOptions = new() { MaxDepth = 60 };

    /// <summary>
    /// Runs <paramref name="script"/> once: an expression, or statements that <c>return</c> a value.
    /// </summary>
    /// <returns>The value as JSON. <c>undefined</c>, and anything else JSON has no form for, is null.</returns>
    /// <exception cref="InvalidOperationException">The script isn't valid, threw, or gave no result.</exception>
    public static async Task<JsonElement> RunAsync(IWebChannel web, string script, CancellationToken ct)
    {
        var body = await FindBodyAsync(web, script, ct).ConfigureAwait(false);
        if (Decode(await web.InvokeScriptAsync(Wrap(body), ct).ConfigureAwait(false)) is not { } json)
            throw new InvalidOperationException("The page gave no result. The script may have run: check the page before running it again.");

        try
        {
            using var doc = JsonDocument.Parse(ReplaceLoneSurrogates(json), s_resultOptions);
            if (doc.RootElement.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"The script failed: {error.GetString()}");
            return doc.RootElement.GetProperty("result").Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The script ran, but its result couldn't be read. It may be nested too deeply.", ex);
        }
    }

    /// <summary>
    /// The function body that runs the script. Which form the script takes is found by having the page parse it in
    /// a function that is never called, so that finding out can't run the script twice.
    /// </summary>
    private static async Task<string> FindBodyAsync(IWebChannel web, string script, CancellationToken ct)
    {
        var expression = $"return (\n{script.TrimEnd().TrimEnd(';')}\n)";
        if (await ParsesAsync(web, expression, ct).ConfigureAwait(false)) return expression;
        if (await ParsesAsync(web, script, ct).ConfigureAwait(false)) return script;

        // Either the script is at fault or nothing runs here. A browser error from this one is worth passing on.
        if (Decode(await web.InvokeScriptAsync($"'{Mark}ok'", ct).ConfigureAwait(false)) != "ok")
            throw new InvalidOperationException("The page can't run scripts at the moment. It may not have loaded, or its tab may not have been shown yet.");
        throw new InvalidOperationException("The script has a syntax error. It has to be an expression, or statements that return a value.");
    }

    private static async Task<bool> ParsesAsync(IWebChannel web, string body, CancellationToken ct)
    {
        try
        {
            return Decode(await web.InvokeScriptAsync($"'{Mark}' + typeof function () {{\n{body}\n}}", ct).ConfigureAwait(false)) == "function";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false; // How some browsers report a syntax error.
        }
    }

    // The script's function is an argument, so that the wrapper's own names aren't in its scope.
    private static string Wrap(string body) =>
        $$"""
        (function (run) {
          try {
            var json = JSON.stringify(run());
            return '{{Mark}}{"result":' + (json === undefined ? 'null' : json) + '}';
          } catch (e) {
            var message = 'unknown error';
            try { message = String(e); } catch (_) { }
            return '{{Mark}}' + JSON.stringify({ error: message });
          }
        })(function () {
        {{body}}
        })
        """;

    /// <summary>What followed the mark, or null if the wrapper didn't run to its end.</summary>
    private static string? Decode(string? result)
    {
        if (result is ['"', ..])
            result = JsonSerializer.Deserialize<string>(result);
        return result is [Mark, ..] ? result[1..] : null;
    }

    /// <summary>
    /// Half an emoji, as cutting a string short can leave, is valid in JavaScript but can't be sent on as JSON.
    /// <c>JSON.stringify</c> writes whole ones as they are, so an escaped surrogate is always a lone one.
    /// </summary>
    private static string ReplaceLoneSurrogates(string json) =>
        EscapedBackslashOrSurrogate().Replace(json, m => m.Value == @"\\" ? m.Value : "\uFFFD");

    [GeneratedRegex(@"\\\\|\\ud[89a-f][0-9a-f]{2}")]
    private static partial Regex EscapedBackslashOrSurrogate();
}
