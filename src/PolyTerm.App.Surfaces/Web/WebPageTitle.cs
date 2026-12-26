using System.Text.Json;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Reads a page's title through a script. WebView2 returns a script's result as JSON (<c>"My page"</c>, quotes
/// included), while WKWebView, WebKitGTK and Windows' older WebView return the plain string. The script puts a
/// mark of its own in front of the title, so the first character of the result says which it is, even for a
/// page whose title really is in quotes.
/// </summary>
internal static class WebPageTitle
{
    private const char Mark = '=';

    public const string Script = "'=' + document.title";

    /// <summary>The title in what the browser returned for <see cref="Script"/>, or empty if there is none.</summary>
    /// <exception cref="JsonException">The result starts as a JSON string but isn't one.</exception>
    public static string Decode(string? result)
    {
        if (result is ['"', ..])
        {
            using var json = JsonDocument.Parse(result);
            try { result = json.RootElement.GetString(); }
            catch (InvalidOperationException ex) { throw new JsonException("The title isn't valid text.", ex); } // Half a surrogate pair.
        }
        return result is [Mark, ..] ? result[1..] : "";
    }
}
