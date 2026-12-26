using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
using Xunit;

namespace PolyTerm.App.Surfaces.Tests;

/// <summary>
/// When a <see cref="WebSurface"/> has the keyboard, and when Windows has to be told that it no longer does (issue #748).
/// </summary>
public sealed class WebSurfaceFocusTests
{
    [AvaloniaFact]
    public void TheKeyboardIsElsewhere_OnlyOnceSomethingElseHasIt_OrThePageIsHidden()
    {
        var box = new TextBox { Height = 30 };
        var page = new WebSurface { Height = 120 };
        var window = new Window { Width = 400, Height = 200, Content = new StackPanel { Children = { box, page } } };
        window.Show();
        Dispatcher.UIThread.RunJobs(); // the window becomes active
        try
        {
            page.FocusPage().Should().BeTrue();
            page.IsKeyboardFocusWithin.Should().BeTrue();
            page.KeyboardIsElsewhere.Should().BeFalse();

            window.FocusManager!.Focus(null);
            page.KeyboardIsElsewhere.Should().BeFalse("on Windows this happens while the browser takes the focus");

            box.Focus();
            page.KeyboardIsElsewhere.Should().BeTrue();

            page.FocusPage();
            page.IsVisible = false;
            page.IsKeyboardFocusWithin.Should().BeFalse();
            page.KeyboardIsElsewhere.Should().BeTrue("typing must not go on into a page that isn't on screen");
            page.FocusPage().Should().BeFalse();
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>On Windows the browser asks for the focus late. Elsewhere a click on the page can come before the window is active.</summary>
    [AvaloniaFact]
    public void OnWindows_ThePageDoesntTakeTheFocusFromADialog()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows only.");
        var box = new TextBox();
        var page = new WebSurface();
        var window = new Window { Width = 400, Height = 200, Content = page };
        var dialog = new Window { Content = box };
        window.Show();
        dialog.Show();
        Dispatcher.UIThread.RunJobs(); // both windows become active
        try
        {
            Raise(window, "Deactivated");
            box.Focus();

            page.FocusPage().Should().BeFalse();
            box.IsFocused.Should().BeTrue();

            dialog.Close();
            Raise(window, "Activated");
            Dispatcher.UIThread.RunJobs();
            page.IsKeyboardFocusWithin.Should().BeTrue("the dialog has gone");
        }
        finally
        {
            dialog.Close();
            window.Close();
        }
    }

    /// <summary>
    /// The switch isn't public API, so a new macOS could drop it. Pages could then take the keyboard from another control
    /// again, without any other sign of it.
    /// </summary>
    [Fact]
    public void OnMacOS_WebKitCanStopAPageTakingTheKeyboard()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only.");
        NativeLibrary.Load("/System/Library/Frameworks/WebKit.framework/WebKit");

        MacWebKeyboard.IsSupportedBy(objc_getClass("WKWebView")).Should().BeTrue();
        MacWebKeyboard.IsSupportedBy(objc_getClass("NSObject")).Should().BeFalse();
    }

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    /// <summary>What the desktop tells a window when a dialog opens or closes over it. Headless windows stay active.</summary>
    private static void Raise(Window window, string platformEvent)
    {
        var platform = window.PlatformImpl!;
        ((Action?)platform.GetType().GetProperty(platformEvent)!.GetValue(platform))!.Invoke();
    }
}
