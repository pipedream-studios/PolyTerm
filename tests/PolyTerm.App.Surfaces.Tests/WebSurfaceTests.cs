using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>
/// Covers <see cref="WebSurface"/> and <see cref="X11WebKeyboard"/> keyboard-input gating (issue #736):
/// on Linux X11, the embedded WebKitGTK window only accepts key events while focus is inside the web surface
/// and not held back, while preserving pointer/button/scroll event mask bits.
/// </summary>
public sealed class WebSurfaceTests
{
    [Fact]
    public void UpdateEventMask_ClearsOnlyKeyMasks_LeavingPointerAndScrollIntact()
    {
        // Typical GDK mask: exposure | pointer motion | button press/release | key press/release | enter/leave | scroll.
        const int pointerAndScroll = (1 << 1) | (1 << 2) | (1 << 8) | (1 << 9) | (1 << 12) | (1 << 13) | (1 << 21);
        const int initial = pointerAndScroll | X11WebKeyboard.KeyMasks;

        var cleared = X11WebKeyboard.UpdateEventMask(initial, acceptKeys: false);
        cleared.Should().Be(pointerAndScroll);
        (cleared & X11WebKeyboard.GdkKeyPressMask).Should().Be(0);
        (cleared & X11WebKeyboard.GdkKeyReleaseMask).Should().Be(0);

        var restored = X11WebKeyboard.UpdateEventMask(cleared, acceptKeys: true);
        restored.Should().Be(initial);
    }

    [AvaloniaFact]
    public void WebSurface_GatesEmbeddedKeyInput_OnFocusAndHeldBack()
    {
        var synced = new List<bool>();
        var quickConnect = new TextBox { Height = 30 };
        var web = new WebSurface { Height = 120, KeyInputStateSynced = synced.Add };
        var window = new Window
        {
            Width = 400,
            Height = 200,
            Content = new StackPanel { Children = { quickConnect, web } },
        };

        try
        {
            window.Show();
            synced.Should().ContainSingle().Which.Should().BeFalse("unfocused web surface starts with key input disabled");
            web.AcceptsKeyInput.Should().BeFalse();

            quickConnect.Focus();
            web.AcceptsKeyInput.Should().BeFalse("typing into another TextBox must not enable web key input");

            // Clicking the web surface focuses it and turns embedded key input on.
            synced.Clear();
            window.MouseDown(new Point(50, 80), MouseButton.Left);
            window.MouseUp(new Point(50, 80), MouseButton.Left);
            web.IsKeyboardFocusWithin.Should().BeTrue();
            web.AcceptsKeyInput.Should().BeTrue();
            synced.Should().Contain(true);

            // Moving focus back to Quick Connect disables embedded key input again.
            synced.Clear();
            quickConnect.Focus();
            web.IsKeyboardFocusWithin.Should().BeFalse();
            web.AcceptsKeyInput.Should().BeFalse();
            synced.Should().Contain(false);

            // Focusing the web surface, then holding surfaces back (broadcast lost target), disables key input.
            window.MouseDown(new Point(50, 80), MouseButton.Left);
            window.MouseUp(new Point(50, 80), MouseButton.Left);
            web.AcceptsKeyInput.Should().BeTrue();

            synced.Clear();
            SurfaceFocus.SetHeldBack(window, true);
            web.AcceptsKeyInput.Should().BeFalse("held-back surfaces must not accept embedded key input");
            synced.Should().Contain(false);

            // Releasing HeldBack restores embedded key input if focus is still within the web surface.
            synced.Clear();
            SurfaceFocus.SetHeldBack(window, false);
            web.AcceptsKeyInput.Should().BeTrue();
            synced.Should().Contain(true);

            // Clearing window focus disables embedded key input.
            synced.Clear();
            window.FocusManager?.Focus(null);
            web.AcceptsKeyInput.Should().BeFalse();
            synced.Should().Contain(false);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Pumps the headless UI dispatcher until <paramref name="task"/> finishes, failing fast if it stalls.</summary>
    private static void PumpUntilDone(Task task)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        task.IsCompleted.Should().BeTrue("dispatched UI work should finish promptly");
    }

    [AvaloniaFact]
    public async Task NavigateAsync_FromBackgroundThread_MarshalsToUiThread()
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var web = new WebSurface();
        int? calledOnThread = null;
        bool? hadUiAccess = null;
        Uri? navigatedTo = null;
        web.NavigateHandler = uri =>
        {
            calledOnThread = Environment.CurrentManagedThreadId;
            hadUiAccess = Dispatcher.UIThread.CheckAccess();
            navigatedTo = uri;
        };

        var ct = TestContext.Current.CancellationToken;
        var target = new Uri("https://example.test/next");
        var call = Task.Run(() => ((IWebViewHost)web).NavigateAsync(target, ct), ct);
        PumpUntilDone(call);
        await call;

        hadUiAccess.Should().BeTrue("NativeWebView.Navigate must run on the UI thread (issue #749)");
        calledOnThread.Should().Be(uiThreadId);
        navigatedTo.Should().Be(target);
    }

    [AvaloniaFact]
    public async Task InvokeScriptAsync_FromBackgroundThread_MarshalsToUiThread_AndReturnsResult()
    {
        var uiThreadId = Environment.CurrentManagedThreadId;
        var web = new WebSurface();
        var scriptDone = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int? calledOnThread = null;
        bool? hadUiAccess = null;
        string? receivedScript = null;
        web.InvokeScriptHandler = script =>
        {
            calledOnThread = Environment.CurrentManagedThreadId;
            hadUiAccess = Dispatcher.UIThread.CheckAccess();
            receivedScript = script;
            return scriptDone.Task;
        };

        var ct = TestContext.Current.CancellationToken;
        var call = Task.Run(() => ((IWebViewHost)web).InvokeScriptAsync("document.title", ct), ct);

        // Pump until the handler has been invoked on the UI thread, then resolve the async script task off-thread.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (calledOnThread is null && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        hadUiAccess.Should().BeTrue("NativeWebView.InvokeScript must run on the UI thread (issue #749)");
        calledOnThread.Should().Be(uiThreadId);
        receivedScript.Should().Be("document.title");
        call.IsCompleted.Should().BeFalse("InvokeScriptAsync should stay pending until the browser task finishes");

        scriptDone.SetResult("My page");
        (await call).Should().Be("My page");
    }

    [AvaloniaFact]
    public async Task InvokeScriptAsync_FromBackgroundThread_PropagatesSyncAndAsyncExceptions()
    {
        var web = new WebSurface();
        var ct = TestContext.Current.CancellationToken;

        web.InvokeScriptHandler = _ => throw new InvalidOperationException("sync boom");
        var syncCall = Task.Run(() => ((IWebViewHost)web).InvokeScriptAsync("x", ct), ct);
        PumpUntilDone(syncCall);
        await FluentActions.Awaiting(() => syncCall).Should().ThrowAsync<InvalidOperationException>().WithMessage("sync boom");

        web.InvokeScriptHandler = _ => Task.FromException<string?>(new InvalidOperationException("async boom"));
        var asyncCall = Task.Run(() => ((IWebViewHost)web).InvokeScriptAsync("x", ct), ct);
        PumpUntilDone(asyncCall);
        await FluentActions.Awaiting(() => asyncCall).Should().ThrowAsync<InvalidOperationException>().WithMessage("async boom");
    }

    [AvaloniaFact]
    public async Task NavigateAndInvokeScript_OnUiThread_RunDirectly()
    {
        var web = new WebSurface();
        Uri? navigatedTo = null;
        web.NavigateHandler = uri => navigatedTo = uri;
        web.InvokeScriptHandler = s => Task.FromResult<string?>($"ok:{s}");

        var ct = TestContext.Current.CancellationToken;
        var target = new Uri("https://example.test/");
        await ((IWebViewHost)web).NavigateAsync(target, ct);
        navigatedTo.Should().Be(target);

        var result = await ((IWebViewHost)web).InvokeScriptAsync("1+1", ct);
        result.Should().Be("ok:1+1");
    }

    [AvaloniaFact]
    public async Task NavigateAndInvokeScript_WhenCancelled_DoNotRunOrHang()
    {
        var web = new WebSurface();
        var ran = false;
        web.NavigateHandler = _ => ran = true;
        web.InvokeScriptHandler = _ =>
        {
            ran = true;
            return new TaskCompletionSource<string?>().Task;
        };

        using var alreadyCancelled = new CancellationTokenSource();
        alreadyCancelled.Cancel();
        await FluentActions.Awaiting(() => ((IWebViewHost)web).NavigateAsync(new Uri("https://example.test/"), alreadyCancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        await FluentActions.Awaiting(() => ((IWebViewHost)web).InvokeScriptAsync("1", alreadyCancelled.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        ran.Should().BeFalse();

        // Cancel while the browser script task is already in flight.
        var started = false;
        var stuck = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        web.InvokeScriptHandler = _ =>
        {
            started = true;
            return stuck.Task;
        };
        using var inFlightCts = new CancellationTokenSource();
        var inFlight = Task.Run(() => ((IWebViewHost)web).InvokeScriptAsync("while(1){}", inFlightCts.Token),
            TestContext.Current.CancellationToken);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!started && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        started.Should().BeTrue();
        inFlightCts.Cancel();
        PumpUntilDone(inFlight);
        await FluentActions.Awaiting(() => inFlight).Should().ThrowAsync<OperationCanceledException>();
    }
}
