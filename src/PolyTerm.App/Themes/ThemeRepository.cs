using System.Net.Http;

namespace PolyTerm.App.Themes;

/// <summary>
/// Downloads the themes repository (issue #564) as the zip GitHub makes of it, which gives the list of themes
/// and their files in one request, from the same commit. Only called when the user asks to see the themes.
/// </summary>
internal static class ThemeRepository
{
    public const string ZipUrl = "https://github.com/pipedream-studios/PolyTerm-Themes/archive/refs/heads/main.zip";

    /// <summary>
    /// The most the repository's zip may be (issue #574). Browse fails for everyone when it is over, so it has to stay
    /// well clear of what the repository holds: a theme's images are at most 1 MiB, and PNG files don't compress,
    /// so this is room for about 50 image themes, and the themes repository's own size check keeps it from being reached.
    /// </summary>
    public const int MaxZip = 64 * 1024 * 1024;

    /// <summary>
    /// How long the download may go without any data arriving. It is not a limit on the download, so a slow connection
    /// can still finish a large zip: at 64 MiB, 30 s for the whole would need 18 Mbit/s.
    /// </summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(30);

    /// <summary>For the whole download, so that a connection that trickles doesn't keep the Browse tab waiting for ever.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(5);

    /// <summary>The repository's zip.</summary>
    /// <param name="cancel">Stops the download, with an <see cref="OperationCanceledException"/>.</param>
    /// <param name="handler">What sends the request, or null for the network. Tests pass one.</param>
    /// <param name="stallLimit">Null for <see cref="StallLimit"/>.</param>
    /// <param name="timeLimit">Null for <see cref="TimeLimit"/>.</param>
    /// <exception cref="ThemeDownloadException">It failed. The message is for the user.</exception>
    public static async Task<byte[]> DownloadAsync(
        CancellationToken cancel, HttpMessageHandler? handler = null, TimeSpan? stallLimit = null, TimeSpan? timeLimit = null)
    {
        var stalls = stallLimit ?? StallLimit;
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limited.CancelAfter(timeLimit ?? TimeLimit);
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(limited.Token);
        stalled.CancelAfter(stalls);
        try
        {
            using var http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PolyTerm");
            using var response = await http.GetAsync(ZipUrl, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            if (!response.IsSuccessStatusCode)
                throw new ThemeDownloadException($"GitHub answered with an error ({(int)response.StatusCode}).");
            if (response.Content.Headers.ContentLength > MaxZip) throw TooLarge();

            await using var body = await response.Content.ReadAsStreamAsync(stalled.Token);
            using var zip = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, stalled.Token)) > 0)
            {
                if (zip.Length + read > MaxZip) throw TooLarge();
                zip.Write(buffer, 0, read);
                stalled.CancelAfter(stalls);
            }
            return zip.ToArray();
        }
        catch (OperationCanceledException ex) when (!cancel.IsCancellationRequested)
        {
            throw new ThemeDownloadException(limited.IsCancellationRequested
                ? "The download took too long."
                : "GitHub took too long to answer.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !cancel.IsCancellationRequested)
        {
            throw new ThemeDownloadException($"GitHub couldn't be reached. Check your network connection.{Environment.NewLine}{ex.Message}", ex);
        }

        static ThemeDownloadException TooLarge() => new($"The download is larger than {MaxZip / (1024 * 1024)} MiB.");
    }
}

/// <summary>The themes repository couldn't be downloaded. The message is for the user.</summary>
internal sealed class ThemeDownloadException(string message, Exception? inner = null) : Exception(message, inner);
