using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using AwesomeAssertions;
using PolyTerm.App.Surfaces.Framebuffer;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Issue #402: in Scancode mode, <see cref="FramebufferSurface"/> sends every character key as a
/// physical key press/release and ignores composed text input so the remote desktop's own keyboard
/// layout interprets key positions (including non-ASCII characters, dead keys, and AltGr on xrdp).
/// </summary>
public sealed class FramebufferSurfaceScancodeTests
{
    [AvaloniaTheory]
    [InlineData(nameof(KeyboardHost.Windows))]
    [InlineData(nameof(KeyboardHost.MacOS))]
    [InlineData(nameof(KeyboardHost.Linux))]
    public void PlainCharacterKey_SendsPhysicalKey_AndIgnoresTextInput(string host)
    {
        var shown = Show(Enum.Parse<KeyboardHost>(host));

        shown.Window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        shown.Window.KeyTextInput("a");
        shown.Window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");

        shown.Channel.Sent.Should().Equal("press key A 'a'", "release key A 'a'");
        shown.Handled.Should().Equal(true);
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void ShiftedCharacterKey_SendsShiftAndPhysicalKey_AndIgnoresTextInput()
    {
        var shown = Show(KeyboardHost.Linux);

        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyPress(Key.A, RawInputModifiers.Shift, PhysicalKey.A, "A");
        shown.Window.KeyTextInput("A");
        shown.Window.KeyRelease(Key.A, RawInputModifiers.Shift, PhysicalKey.A, "A");
        shown.Window.KeyRelease(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null);

        shown.Channel.Sent.Should().Equal(
            "press Shift_L", "press key A 'A'", "release key A 'A'", "release Shift_L");
        shown.Window.Close();
    }

    [AvaloniaTheory]
    [InlineData(PhysicalKey.IntlRo, "key IntlRo")]
    [InlineData(PhysicalKey.IntlBackslash, "key IntlBackslash '\\'")]
    [InlineData(PhysicalKey.Equal, "key Equal '='")]
    public void DeadOrIsoKeyWithNoCharacter_StillSendsPhysicalKey(PhysicalKey physicalKey, string expectedKey)
    {
        var shown = Show(KeyboardHost.Linux);

        shown.Window.KeyPress(Key.None, RawInputModifiers.None, physicalKey, null);
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, physicalKey, null);

        shown.Channel.Sent.Should().Equal($"press {expectedKey}", $"release {expectedKey}");
        shown.Handled.Should().Equal(true);
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void OptionOnMacOS_IsSentImmediately_NotHeldBack()
    {
        var shown = Show(KeyboardHost.MacOS);

        shown.Window.KeyPress(Key.RightAlt, RawInputModifiers.Alt, PhysicalKey.AltRight, null);
        shown.Window.KeyPress(Key.E, RawInputModifiers.Alt, PhysicalKey.E, "€");
        shown.Window.KeyTextInput("€");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.Alt, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.RightAlt, RawInputModifiers.None, PhysicalKey.AltRight, null);

        shown.Channel.Sent.Should().Equal(
            "press Alt_R", "press key E 'e'", "release key E 'e'", "release Alt_R");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void MacOSInScancodeMode_DoesNotRequestLocalTextComposition()
    {
        var (window, surface, _, _) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.KeyboardHost = KeyboardHost.MacOS;
        var request = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = InputElement.TextInputMethodClientRequestedEvent,
        };

        surface.RaiseEvent(request);

        request.Client.Should().BeNull();
        window.Close();
    }

    [AvaloniaFact]
    public void LinuxAltGrReportedAsKeyNone_SendsRightAlt_AndReleasesOnFocusLoss()
    {
        var shown = Show(KeyboardHost.Linux);

        shown.Window.KeyPress(Key.None, RawInputModifiers.None, PhysicalKey.AltRight, null);
        shown.Window.KeyPress(Key.E, RawInputModifiers.None, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "€");
        shown.Other.Focus();

        shown.Channel.Sent.Should().Equal(
            "press Alt_R", "press key E 'e'", "release key E 'e'", "release Alt_R");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void WindowsAltGr_SendsModifiersAndPhysicalKey()
    {
        var shown = Show(KeyboardHost.Windows);
        var altGr = RawInputModifiers.Control | RawInputModifiers.Alt;

        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.RightAlt, altGr, PhysicalKey.AltRight, null);
        shown.Window.KeyPress(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyTextInput("€");
        shown.Window.KeyRelease(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.RightAlt, RawInputModifiers.Control, PhysicalKey.AltRight, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        shown.Channel.Sent.Should().Equal(
            "press Control_L", "press Alt_R", "press key E 'e'", "release key E 'e'",
            "release Alt_R", "release Control_L");
        shown.Window.Close();
    }

    [AvaloniaTheory]
    [InlineData(Key.K, PhysicalKey.K)]
    [InlineData(Key.P, PhysicalKey.P)]
    public void PolyTermsOwnShortcuts_AreStillLeftForTheWindow(Key key, PhysicalKey physicalKey)
    {
        var shown = Show(KeyboardHost.Windows);

        shown.Window.KeyPress(key, RawInputModifiers.Control | RawInputModifiers.Shift, physicalKey, null);

        shown.Channel.Sent.Should().BeEmpty();
        shown.Handled.Should().Equal(false);
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LosingFocus_ReleasesHeldCharacterKeyBeforeModifier()
    {
        var shown = Show(KeyboardHost.Linux);
        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyPress(Key.A, RawInputModifiers.Shift, PhysicalKey.A, "A");

        shown.Other.Focus();

        shown.Channel.Sent.Should().Equal(
            "press Shift_L", "press key A 'A'", "release key A 'A'", "release Shift_L");
        shown.Window.Close();
    }

    private sealed record Shown(Window Window, Button Other, FramebufferSurfaceInputTests.RecordingChannel Channel,
        List<bool> Handled);

    private static Shown Show(KeyboardHost host)
    {
        var (window, surface, channel, other) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.KeyboardHost = host;
        var handled = new List<bool>();
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => handled.Add(e.Handled),
            RoutingStrategies.Bubble, handledEventsToo: true);
        return new Shown(window, other, channel, handled);
    }
}
