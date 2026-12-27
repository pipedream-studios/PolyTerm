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
    private DroppedClickWatcher? _droppedClicks;
    private WindowBase? _linuxWindow;
    private Avalonia.Platform.IPlatformHandle? _topLevelHandle;

    /// <summary>
    /// Whether this surface currently allows the embedded browser to have key events (X11) or to ask for them (macOS).
    /// Exposed internally for headless focus tests.
    /// </summary>
    internal bool AcceptsKeyInput => IsKeyboardFocusWithin && !SurfaceFocus.GetHeldBack(this);

    /// <summary>Optional test hook notified whenever the surface syncs that state to the browser.</summary>
    internal Action<bool>? KeyInputStateSynced { get; set; }

    /// <summary>Optional test hooks replacing the <see cref="NativeWebView"/> calls so headless tests can assert UI-thread dispatch.</summary>
    internal Action<Uri>? NavigateHandler { get; set; }
    internal Func<string, Task<string?>>? InvokeScriptHandler { get; set; }

    public WebSurface()
    {
        _webView = new NativeWebView();
        _webView.NavigationCompleted += OnNavigationCompleted;
        _webView.AdapterCreated += (_, _) => UpdateKeyInputState(track: true);
        _webView.AdapterCreated += (_, _) => Dispatcher.UIThread.Post(RefocusPage, DispatcherPriority.Loaded);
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
        _topLevelHandle = TopLevel.GetTopLevel(this)?.TryGetPlatformHandle();
        if (OperatingSystem.IsLinux() && TopLevel.GetTopLevel(this) is WindowBase linuxWindow)
        {
            _linuxWindow = linuxWindow;
            linuxWindow.Activated += OnLinuxWindowActivated;
        }
        Reattach(Channel);
        UpdateKeyInputState(); // It may have changed while this was off screen.
        if (OperatingSystem.IsMacOS() && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _droppedClicks?.Stop();
            _droppedClicks = new DroppedClickWatcher(topLevel, () => MacMouse.LeftButtonIsDown, () =>
            {
                if (IsKeyboardFocusWithin) MacMouse.RepeatClick(topLevel);
            });
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_linuxWindow is not null)
        {
            _linuxWindow.Activated -= OnLinuxWindowActivated;
            _linuxWindow = null;
        }
        X11WebKeyboard.SetAcceptsKeys(_webView.TryGetPlatformHandle(), _topLevelHandle, accept: false);
        _topLevelHandle = null;
        _droppedClicks?.Stop();
        _droppedClicks = null;
        Detach();
    }

    private void OnLinuxWindowActivated(object? sender, EventArgs e)
    {
        if (AcceptsKeyInput) UpdateKeyInputState();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ChannelProperty)
            Reattach(change.NewValue as IWebChannel);
        else if (change.Property == SurfaceFocus.HeldBackProperty
                 || change.Property == IsKeyboardFocusWithinProperty
                 || change.Property == SurfaceShortcuts.TableProperty)
            UpdateKeyInputState();

        // Posted, as what has the focus instead isn't known yet.
        if (change.Property == IsKeyboardFocusWithinProperty && !IsKeyboardFocusWithin)
            Dispatcher.UIThread.Post(GiveKeyboardBack, DispatcherPriority.Send);
    }

    /// <summary>
    /// Whether the keyboard is meant for something other than this page. Nothing at all having the focus doesn't say so
    /// while the page is on screen: on Windows that is also how it is for a moment while the browser takes the focus.
    /// </summary>
    internal bool KeyboardIsElsewhere => !IsKeyboardFocusWithin
        && (!IsEffectivelyVisible || TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is not null);

    private void GiveKeyboardBack()
    {
        if (KeyboardIsElsewhere)
            Win32WebKeyboard.GiveBack(_webView.TryGetPlatformHandle(), TopLevel.GetTopLevel(this)?.TryGetPlatformHandle());
    }

    /// <summary>
    /// On X11 the embedded browser would otherwise steal keys whenever the mouse rests over it,
    /// even while another control in the app owns focus (see <see cref="X11WebKeyboard"/>). On macOS a page that focuses
    /// itself would take them (see <see cref="MacWebKeyboard"/>).
    /// </summary>
    private void UpdateKeyInputState(bool track = false)
    {
        // Off screen there is no input to gate, and the page's window may be going.
        if (!this.IsAttachedToVisualTree()) return;
        var accept = AcceptsKeyInput;
        KeyInputStateSynced?.Invoke(accept);
        _topLevelHandle ??= TopLevel.GetTopLevel(this)?.TryGetPlatformHandle();
        X11WebKeyboard.SetAcceptsKeys(_webView.TryGetPlatformHandle(), _topLevelHandle, accept, track, SurfaceShortcuts.GetTable(this));
        MacWebKeyboard.SetMayTakeKeyboard(_webView.TryGetPlatformHandle(), accept);
    }

    /// <summary>Ensures pointer hits land on this surface when no native child window intercepts them (e.g. headless tests).</summary>
    bool ICustomHitTest.HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    /// <summary>Clicking the surface when Avalonia handles the click moves focus to the embedded web view.</summary>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _webView.Focus();
    }

    /// <summary>
    /// Gives the page the keyboard. Its browser may still be starting: it gets the keyboard once it is there, unless the
    /// focus has gone elsewhere by then.
    /// </summary>
    public bool FocusPage() => _webView.Focus();

    /// <summary>
    /// The web view passes its focus on to a browser as it is made. The browser may not be in the window at that moment,
    /// and then ignores it, so this does it again once it is. Focusing what is focused already does nothing, hence the
    /// detour.
    /// </summary>
    private void RefocusPage()
    {
        if (!_webView.IsFocused || SurfaceFocus.GetHeldBack(this)) return;
        TopLevel.GetTopLevel(this)?.FocusManager?.Focus(null);
        _webView.Focus();
    }

    /// <summary>
    /// On Windows the browser says it got the keyboard a moment after it did, and the web view then takes Avalonia's
    /// focus. If a dialog has opened in between, as when a tab is double-clicked to rename it, the dialog must keep it,
    /// and the page gets it once the dialog has closed.
    /// </summary>
    protected override void OnGettingFocus(FocusChangingEventArgs e)
    {
        base.OnGettingFocus(e);
        if (!OperatingSystem.IsWindows() || TopLevel.GetTopLevel(this) is not WindowBase { IsActive: false } window) return;
        if (!e.TryCancel()) return;
        window.Activated -= OnWindowActivated;
        window.Activated += OnWindowActivated;
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        ((WindowBase)sender!).Activated -= OnWindowActivated;
        // After the window has put the focus back where it was before the dialog.
        Dispatcher.UIThread.Post(() =>
        {
            if (!SurfaceFocus.GetHeldBack(this)) FocusPage();
        }, DispatcherPriority.Loaded);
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
