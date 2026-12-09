using System.Net.Http;

namespace PolyTerm.App.Themes;

/// <summary>
/// Downloads the themes repository (issue #564) as the zip GitHub makes of it, which gives the list of themes
/// and their files in one request, from the same commit. Only called when the user asks to see the themes.
/// </summary>
internal static class ThemeRepository
{
    public const string ZipUrl = "https://github.com/pipedream-studios/PolyTerm-Themes/archive/refs/heads/main.zip";

    /// <summary>For the whole download, not just for the first answer.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    /// <summary>The repository's zip.</summary>
    /// <param name="cancel">Stops the download, with an <see cref="OperationCanceledException"/>.</param>
    /// <param name="handler">What sends the request, or null for the network. Tests pass one.</param>
    /// <param name="timeLimit">Null for <see cref="TimeLimit"/>.</param>
    /// <exception cref="ThemeDownloadException">It failed. The message is for the user.</exception>
    public static async Task<byte[]> DownloadAsync(
        CancellationToken cancel, HttpMessageHandler? handler = null, TimeSpan? timeLimit = null)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limited.CancelAfter(timeLimit ?? TimeLimit);
        try
        {
            using var http = new HttpClient(handler ?? new SocketsHttpHandler()) { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("PolyTerm");
            using var response = await http.GetAsync(ZipUrl, HttpCompletionOption.ResponseHeadersRead, limited.Token);
            if (!response.IsSuccessStatusCode)
                throw new ThemeDownloadException($"GitHub answered with an error ({(int)response.StatusCode}).");

            await using var body = await response.Content.ReadAsStreamAsync(limited.Token);
            using var zip = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await body.ReadAsync(buffer, limited.Token)) > 0)
            {
                if (zip.Length + read > ThemePackage.MaxZipBytes)
                    throw new ThemeDownloadException($"The download is larger than {ThemePackage.MaxZipBytes / (1024 * 1024)} MiB.");
                zip.Write(buffer, 0, read);
            }
            return zip.ToArray();
        }
        catch (OperationCanceledException ex) when (!cancel.IsCancellationRequested)
        {
            throw new ThemeDownloadException("GitHub took too long to answer.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !cancel.IsCancellationRequested)
        {
            throw new ThemeDownloadException($"GitHub couldn't be reached. Check your network connection.{Environment.NewLine}{ex.Message}", ex);
        }
    }
}

/// <summary>The themes repository couldn't be downloaded. The message is for the user.</summary>
internal sealed class ThemeDownloadException(string message, Exception? inner = null) : Exception(message, inner);
