using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Web;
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
}
