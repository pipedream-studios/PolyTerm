using System.Net;
using System.Net.Http;

namespace PolyTerm.App.Themes;

/// <summary>
/// Downloads from the themes repository (issues #564 and #628). The repository publishes a release on every merge,
/// with an index of its themes and a zip for each. <see cref="GetIndexAsync"/> gets the index of the newest release, which is all
/// it takes to show the list; a theme's zip is only downloaded when it is installed, updated or its icons are drawn.
/// Only called when the user asks to see the themes.
/// </summary>
internal static class ThemeRepository
{
    private const string Releases = "https://github.com/pipedream-studios/PolyTerm-Themes/releases";

    /// <summary>The index of the newest release. GitHub sends it on to that release's own file, and doesn't cache that answer.</summary>
    public const string IndexUrl = Releases + "/latest/download/" + ThemeIndex.FileName;

    /// <summary>
    /// How long the download may go without any data arriving. It is not a limit on the download, so a slow connection
    /// can still finish one.
    /// </summary>
    public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(30);

    /// <summary>For a whole download, so that a connection that trickles doesn't keep the Browse tab waiting for ever.</summary>
    public static readonly TimeSpan TimeLimit = TimeSpan.FromMinutes(5);

    /// <summary>Where a theme's zip is: in the release the index is for, whose files never change.</summary>
    public static string ZipUrl(ThemeIndex index, IndexTheme theme) => $"{Releases}/download/{index.Tag}/{theme.Zip.Name}";

    /// <summary>The newest release's index.</summary>
    /// <param name="cancel">Stops the download, with an <see cref="OperationCanceledException"/>.</param>
    /// <param name="handler">What sends the request, or null for the network. Tests pass one.</param>
    /// <exception cref="ThemeDownloadException">It couldn't be downloaded. The message is for the user.</exception>
    /// <exception cref="InvalidDataException">It was downloaded, but it can't be used, and the message says why.</exception>
    public static async Task<ThemeIndex> GetIndexAsync(CancellationToken cancel, HttpMessageHandler? handler = null)
    {
        var bytes = await DownloadAsync(new Uri(IndexUrl), ThemeIndex.MaxBytes, cancel, handler);
        return ThemeIndex.Parse(bytes);
    }

    /// <summary>
    /// A theme's zip, checked against the size and SHA-256 the index gives for it. Bytes that don't match are never
    /// returned: they would be a damaged download, or a release that isn't the one the index is for.
    /// </summary>
    /// <exception cref="ThemeDownloadException">It couldn't be downloaded, or isn't what the index says it is. The message is for the user.</exception>
    public static async Task<byte[]> GetZipAsync(
        ThemeIndex index, IndexTheme theme, CancellationToken cancel, HttpMessageHandler? handler = null)
    {
        var zip = await DownloadAsync(new Uri(ZipUrl(index, theme)), theme.Zip.Size, cancel, handler);
        if (zip.Length != theme.Zip.Size || ThemeIndex.Hash(zip) != theme.Zip.Sha256)
            throw new ThemeDownloadException($"The download of \"{theme.Id}\" isn't the one the themes index describes, so it was not used.");
        return zip;
    }

    /// <summary>Where a terminal scheme's zip is (issue #676): in the same release as the themes.</summary>
    public static string ZipUrl(ThemeIndex index, IndexScheme scheme) => $"{Releases}/download/{index.Tag}/{scheme.Zip.Name}";

    /// <summary>A terminal scheme's zip, checked against the size and SHA-256 the index gives for it, as a theme's is.</summary>
    /// <exception cref="ThemeDownloadException">It couldn't be downloaded, or isn't what the index says it is. The message is for the user.</exception>
    public static async Task<byte[]> GetZipAsync(
        ThemeIndex index, IndexScheme scheme, CancellationToken cancel, HttpMessageHandler? handler = null)
    {
        var zip = await DownloadAsync(new Uri(ZipUrl(index, scheme)), scheme.Zip.Size, cancel, handler);
        if (zip.Length != scheme.Zip.Size || ThemeIndex.Hash(zip) != scheme.Zip.Sha256)
            throw new ThemeDownloadException($"The download of \"{scheme.Id}\" isn't the one the themes index describes, so it was not used.");
        return zip;
    }

    /// <summary>Downloads <paramref name="url"/>, which can't be longer than <paramref name="maxBytes"/>.</summary>
    /// <param name="stallLimit">Null for <see cref="StallLimit"/>.</param>
    /// <param name="timeLimit">Null for <see cref="TimeLimit"/>.</param>
    /// <exception cref="ThemeDownloadException">It failed. The message is for the user.</exception>
    public static async Task<byte[]> DownloadAsync(
        Uri url, long maxBytes, CancellationToken cancel, HttpMessageHandler? handler = null,
        TimeSpan? stallLimit = null, TimeSpan? timeLimit = null)
    {
        using var download = new MemoryStream();
        await DownloadAsync(url, download, maxBytes, cancel, handler, stallLimit, timeLimit);
        return download.ToArray();
    }

    /// <summary>The same, written to <paramref name="destination"/> as it arrives. If it fails, part of it may have been written.</summary>
    /// <param name="progress">Told about it at most once for each percent, or for each MiB when GitHub doesn't say how long it is.</param>
    public static async Task DownloadAsync(
        Uri url, Stream destination, long maxBytes, CancellationToken cancel, HttpMessageHandler? handler = null,
        TimeSpan? stallLimit = null, TimeSpan? timeLimit = null, IProgress<Updates.DownloadProgress>? progress = null)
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
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            if (!response.IsSuccessStatusCode)
                throw new ThemeDownloadException($"GitHub answered with an error ({(int)response.StatusCode}).") { Status = response.StatusCode };
            var total = response.Content.Headers.ContentLength;
            if (total > maxBytes) throw TooLarge(maxBytes);

            await using var body = await response.Content.ReadAsStreamAsync(stalled.Token);
            var buffer = new byte[81920];
            var (done, reported) = (0L, 0L);
            var step = total / 100 ?? 1024 * 1024;
            int read;
            while ((read = await body.ReadAsync(buffer, stalled.Token)) > 0)
            {
                done += read;
                if (done > maxBytes) throw TooLarge(maxBytes);
                await WriteAsync(buffer.AsMemory(0, read));
                stalled.CancelAfter(stalls);
                if (done - reported < step && done != total) continue;
                reported = done;
                progress?.Report(new(done, total));
            }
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

        // Not the network's fault, so it mustn't be reported as that.
        async Task WriteAsync(ReadOnlyMemory<byte> data)
        {
            try
            {
                await destination.WriteAsync(data, cancel);
            }
            catch (IOException ex)
            {
                throw new ThemeDownloadException($"The download couldn't be saved.{Environment.NewLine}{ex.Message}", ex);
            }
        }

        static ThemeDownloadException TooLarge(long max) =>
            new(max >= 1024 * 1024
                ? $"The download is larger than {max / (1024 * 1024)} MiB."
                : $"The download is larger than the {max} bytes it should be.");
    }
}

/// <summary>Something from the themes repository couldn't be downloaded. The message is for the user.</summary>
internal sealed class ThemeDownloadException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The error GitHub answered with, or null when that isn't what went wrong.</summary>
    public HttpStatusCode? Status { get; init; }
}
