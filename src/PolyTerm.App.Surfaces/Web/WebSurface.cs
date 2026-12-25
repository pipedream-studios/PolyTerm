using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Rendering;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PolyTerm.Engine;

namespace PolyTerm.App.Surfaces.Web;

/// <summary>
/// Hosts an embedded browser tab bound to an <see cref="IWebChannel"/>, wrapping Avalonia's
/// <see cref="NativeWebView"/> (not subclassing it — unlike a <see cref="NativeControlHost"/>
/// subclass, <see cref="NativeWebView"/> isn't designed to be subclassed). Registers itself onto
/// the channel via <see cref="IWebChannel.AttachHost"/> once
/// actually attached to the visual tree — see <see cref="IWebChannel"/>'s own doc comment for why
/// that handshake exists.
/// </summary>
public sealed class WebSurface : Decorator, IWebViewHost, ICustomHitTest
{
    public static readonly StyledProperty<IWebChannel?> ChannelProperty =
        AvaloniaProperty.Register<WebSurface, IWebChannel?>(nameof(Channel));

    public IWebChannel? Channel
    {
        get => GetValue(ChannelProperty);
        set => SetValue(ChannelProperty, value);
    }

    /// <summary>The page's document title, refreshed after each navigation — bound one-way-to-source onto <c>SessionTabViewModel.OscTitle</c>, matching the terminal surface's OSC-title convention.</summary>
    public static readonly StyledProperty<string> PageTitleProperty =
        AvaloniaProperty.Register<WebSurface, string>(nameof(PageTitle), defaultValue: "");

    public string PageTitle
    {
        get => GetValue(PageTitleProperty);
        set => SetValue(PageTitleProperty, value);
    }

    private readonly NativeWebView _webView;
    private IWebChannel? _attachedChannel;

    /// <summary>
    /// Whether this surface currently allows the embedded browser's X11 window to receive key events.
    /// Exposed internally for headless focus tests.
    /// </summary>
    internal bool AcceptsKeyInput => IsKeyboardFocusWithin && !SurfaceFocus.GetHeldBack(this);

    /// <summary>Optional test hook notified whenever the surface syncs its embedded X11 key state.</summary>
    internal Action<bool>? KeyInputStateSynced { get; set; }

    /// <summary>Optional test hooks replacing the <see cref="NativeWebView"/> calls so headless tests can assert UI-thread dispatch.</summary>
    internal Action<Uri>? NavigateHandler { get; set; }
    internal Func<string, Task<string?>>? InvokeScriptHandler { get; set; }

    public WebSurface()
    {
        _webView = new NativeWebView();
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.AdapterCreated += (_, _) => UpdateKeyInputState(track: true);
        Child = _webView;
        AutomationProperties.SetAutomationId(this, "WebSurface");
    }

    // Decorator's own default automation peer doesn't surface this control (or its AutomationId) in
    // the UIA tree at all - confirmed live via FlaUI: without this override, "WebSurface" was
    // unreachable by AutomationId even though the NativeWebView child rendered and navigated
    // correctly. A plain ControlAutomationPeer is enough to make the AutomationId set below queryable.
    protected override AutomationPeer OnCreateAutomationPeer() => new ControlAutomationPeer(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Reattach(Channel);
        UpdateKeyInputState(); // It may have changed while this was off screen.
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Detach();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChannelProperty)
            Reattach(change.NewValue as IWebChannel);
        else if (change.Property == SurfaceFocus.HeldBackProperty || change.Property == IsKeyboardFocusWithinProperty)
            UpdateKeyInputState();
    }

    /// <summary>
    /// On X11 the embedded browser would otherwise steal keys whenever the mouse rests over it,
    /// even while another control in the app owns focus (see <see cref="X11WebKeyboard"/>).
    /// </summary>
    private void UpdateKeyInputState(bool track = false)
    {
        // Off screen there is no input to gate, and the page's window may be going.
        if (!this.IsAttachedToVisualTree()) return;
        var accept = AcceptsKeyInput;
        KeyInputStateSynced?.Invoke(accept);
        X11WebKeyboard.SetAcceptsKeys(_webView.TryGetPlatformHandle(), accept, track);
    }

    /// <summary>Ensures pointer hits land on this surface when no native child window intercepts them (e.g. headless tests).</summary>
    bool ICustomHitTest.HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    /// <summary>Clicking the surface when Avalonia handles the click moves focus to the embedded web view.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _webView.Focus();
    }

    private void Reattach(IWebChannel? channel)
    {
        Detach();
        _attachedChannel = channel;
        if (channel is null)
            return;

        channel.AttachHost(this);
        _webView.Source = channel.CurrentUri;
    }

    private void Detach()
    {
        if (_attachedChannel is null)
            return;
        _attachedChannel.AttachHost(null);
        _attachedChannel = null;
    }

    private async void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        UpdateKeyInputState();
        _attachedChannel?.ReportNavigated(_webView.Source);
        // async void: a failing title read shouldn't crash the app, just leave PageTitle stale.
        try { PageTitle = WebPageTitle.Decode(await _webView.InvokeScript(WebPageTitle.Script)); }
        catch { /* best-effort title only */ }
    }

    // ─── IWebViewHost — lets PolyTerm.Protocols.Web drive the real control without an Avalonia dependency ───
    // Callers such as McpBridgeService run on background threads, while NativeWebView wraps platform
    // controls (WebView2 on Windows, WKWebView on macOS, WebKitGTK on Linux) that must be called on
    // the UI thread (issue #749).

    Task IWebViewHost.NavigateAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Dispatcher.UIThread.CheckAccess())
        {
            NavigateCore(uri);
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(() => NavigateCore(uri), DispatcherPriority.Normal, ct).GetTask();
    }

    async Task<string?> IWebViewHost.InvokeScriptAsync(string script, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pending = Dispatcher.UIThread.CheckAccess()
            ? InvokeScriptCore(script)
            : await Dispatcher.UIThread.InvokeAsync(() => InvokeScriptCore(script), DispatcherPriority.Normal, ct)
                .GetTask().ConfigureAwait(false);
        if (!ct.CanBeCanceled)
            return await pending.ConfigureAwait(false);
        try
        {
            return await pending.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _ = pending.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private void NavigateCore(Uri uri)
    {
        if (NavigateHandler is { } handler)
            handler(uri);
        else
            _webView.Navigate(uri);
    }

    private Task<string?> InvokeScriptCore(string script) =>
        InvokeScriptHandler is { } handler ? handler(script) : _webView.InvokeScript(script);

    /// <summary>
    /// Not implemented in this pass — always returns null (the documented "unsupported" outcome).
    /// <see cref="NativeWebView.TryGetPlatformHandle"/> exposes a real capture path on Windows
    /// (<c>IWindowsWebView2PlatformHandle.CoreWebView2</c> → <c>ICoreWebView2.CapturePreviewAsync</c>),
    /// but that interface is a raw COM vtable — calling it correctly means declaring every preceding
    /// <c>ICoreWebView2</c> member in exact ABI order plus a callback COM interface for the
    /// completion handler, none of which can be verified without a live WebView2 instance to test
    /// against. Left as a follow-up rather than shipped as unverified interop code.
    /// </summary>
    Task<byte[]?> IWebViewHost.CaptureScreenshotAsync(CancellationToken ct) =>
        Task.FromResult<byte[]?>(null);
}
