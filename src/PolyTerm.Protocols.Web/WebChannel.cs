using PolyTerm.Engine;

namespace PolyTerm.Protocols.Web;

/// <summary>
/// Default <see cref="IWebChannel"/> implementation. Thin and mostly passive by design — see this
/// module's own <see cref="WebSession"/> doc comment for why: the real browser control doesn't exist
/// until the App builds a <c>WebSurface</c> for this session's tab, well after <see cref="WebSession.ConnectAsync"/>
/// has already returned, so there's nothing for this channel to actively drive until a host attaches.
/// </summary>
public sealed class WebChannel : IWebChannel
{
    private volatile IWebViewHost? _host;
    private volatile Uri _currentUri;

    public Uri CurrentUri => _currentUri;

    public event EventHandler<Uri>? Navigated;

    public WebChannel(Uri initialUri) => _currentUri = initialUri;

    public async Task NavigateAsync(Uri uri, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_host is { } host)
            await host.NavigateAsync(uri, ct).ConfigureAwait(false);
        _currentUri = uri;
        Navigated?.Invoke(this, uri);
    }

    public void AttachHost(IWebViewHost? host) => _host = host;

    public void ReportNavigated(Uri uri)
    {
        _currentUri = uri;
        Navigated?.Invoke(this, uri);
    }

    public Task<string?> InvokeScriptAsync(string script, CancellationToken ct = default) =>
        _host?.InvokeScriptAsync(script, ct) ?? Task.FromResult<string?>(null);

    public Task<byte[]?> CaptureScreenshotAsync(CancellationToken ct = default) =>
        _host?.CaptureScreenshotAsync(ct) ?? Task.FromResult<byte[]?>(null);
}
