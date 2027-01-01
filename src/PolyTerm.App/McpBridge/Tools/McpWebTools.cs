using System.Text.Json;
using PolyTerm.App.McpBridge.Approval;

namespace PolyTerm.App.McpBridge.Tools;

/// <summary>
/// The <c>webview_*</c> tools, for embedded HTTP/S sessions.
/// A dedicated tool set rather than reusing <see cref="McpFramebufferTools"/>: framebuffer_click/type are
/// pixel-coordinate and X11-keysym based, calibrated against IFramebufferChannel.Width/Height —
/// neither concept applies to a DOM, and force-fitting them would either misinterpret coordinates
/// against page reflow/zoom or grow a hidden DOM-vs-pixel branch into that capability-scoped code.
/// </summary>
internal sealed class McpWebTools(McpSessionTracker tracker, McpApprovalCheck approvals)
{
    public async Task<object> WebNavigateAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var url       = @params.GetProperty("url").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        // A file: or javascript: address would reach past the web page the connection is for.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The url has to be a full http:// or https:// address.");

        var approval = await approvals.CheckAsync(McpAction.WebNavigate, entry, $"navigate to {url}", ct).ConfigureAwait(false);
        await web.NavigateAsync(uri, ct).ConfigureAwait(false);
        return new { ok = true, approval = approval.ToResponse() };
    }

    public object WebGetUrl(JsonElement @params)
    {
        var sessionId = SessionIdParam.Get(@params);
        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        return new { url = web.CurrentUri.ToString() };
    }

    public async Task<object> WebScreenshotAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        // CaptureScreenshotAsync already returns PNG-encoded bytes (WebView2's CapturePreviewAsync,
        // where implemented) — unlike FramebufferScreenshotAsync's raw pixels, this must NOT be
        // routed through RemoteDesktop.EncodePngBase64Async, which would try to reinterpret
        // already-compressed PNG bytes as a raw row-major pixel buffer.
        var png = await web.CaptureScreenshotAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Screenshot capture isn't available for this session.");
        return new { image_base64 = Convert.ToBase64String(png) };
    }

    public async Task<object> WebInvokeScriptAsync(JsonElement @params, CancellationToken ct)
    {
        var sessionId = SessionIdParam.Get(@params);
        var script    = @params.GetProperty("script").GetString()!;

        var entry = tracker.GetEntry(sessionId);
        if (entry.Session.Web is not { } web)
            throw new InvalidOperationException("Session has no embedded web view.");

        var approval = await approvals.CheckAsync(McpAction.WebInvokeScript, entry, $"run script: {script}", ct).ConfigureAwait(false);
        var result = await WebScript.RunAsync(web, script, ct).ConfigureAwait(false);
        return new { result, approval = approval.ToResponse() };
    }
}
