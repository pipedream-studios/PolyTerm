using Avalonia.Controls;
using Avalonia;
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
    public void WindowsAltGr_DropsSyntheticLeftCtrl_AndSendsRightAltAndPhysicalKey()
    {
        var shown = Show(KeyboardHost.Windows);
        var altGr = RawInputModifiers.Control | RawInputModifiers.Alt;

        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.RightAlt, altGr, PhysicalKey.AltRight, null);
        shown.Window.KeyPress(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyTextInput("€");
        shown.Window.KeyRelease(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.Alt, PhysicalKey.ControlLeft, null);
        shown.Window.KeyRelease(Key.RightAlt, RawInputModifiers.None, PhysicalKey.AltRight, null);

        shown.Channel.Sent.Should().Equal(
            "press Alt_R", "press key E 'e'", "release key E 'e'", "release Alt_R");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void WindowsAltGr_AutoRepeatAndReverseRelease_NeverSendsControl()
    {
        var shown = Show(KeyboardHost.Windows);
        var altGr = RawInputModifiers.Control | RawInputModifiers.Alt;

        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.RightAlt, altGr, PhysicalKey.AltRight, null);
        // Holding AltGr long enough on Windows auto-repeats synthetic LeftCtrl before RightAlt.
        shown.Window.KeyPress(Key.LeftCtrl, altGr, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.E, altGr, PhysicalKey.E, "€");
        shown.Window.KeyRelease(Key.RightAlt, RawInputModifiers.Control, PhysicalKey.AltRight, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        shown.Channel.Sent.Should().Equal(
            "press Alt_R", "press key E 'e'", "release key E 'e'", "release Alt_R");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void WindowsCtrlShortcutsAndTap_StillSendLeftCtrlInOrder()
    {
        var shown = Show(KeyboardHost.Windows);

        // Ctrl+C
        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        shown.Window.KeyRelease(Key.C, RawInputModifiers.Control, PhysicalKey.C, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        // Ctrl+Shift+A
        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyPress(Key.A, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.A, null);
        shown.Window.KeyRelease(Key.A, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.A, null);
        shown.Window.KeyRelease(Key.LeftShift, RawInputModifiers.Control, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        // Tapping LeftCtrl on its own
        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        shown.Channel.Sent.Should().Equal(
            "press Control_L", "press key C 'c'", "release key C 'c'", "release Control_L",
            "press Control_L", "press Shift_L", "press key A 'A'", "release key A 'A'", "release Shift_L", "release Control_L",
            "press Control_L", "release Control_L");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void WindowsCtrlClick_FlushesLeftCtrlBeforeClick()
    {
        var shown = Show(KeyboardHost.Windows);
        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);

        var middle = new Avalonia.Point(50, 50);
        shown.Window.MouseDown(middle, MouseButton.Left, RawInputModifiers.Control);
        shown.Window.MouseUp(middle, MouseButton.Left, RawInputModifiers.Control);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        shown.Channel.SentExceptMoves.Should().Equal(
            "press Control_L", "press Left", "release Left", "release Control_L");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void WindowsRealCtrlPlusRightAlt_FlushesControlWhenSeparatedInTime()
    {
        var clock = 1000;
        var shown = Show(KeyboardHost.Windows);
        shown.Surface.ReadMessageTime = () => clock;
        var ctrlAlt = RawInputModifiers.Control | RawInputModifiers.Alt;

        // Real Ctrl+RightAlt shortcut (for example on a US layout without AltGr): LeftCtrl and
        // RightAlt arrive in separate ticks, so Control_L must be flushed rather than dropped.
        shown.Window.KeyPress(Key.LeftCtrl, RawInputModifiers.Control, PhysicalKey.ControlLeft, null);
        clock = 1100;
        shown.Window.KeyPress(Key.RightAlt, ctrlAlt, PhysicalKey.AltRight, null);
        shown.Window.KeyPress(Key.T, ctrlAlt, PhysicalKey.T, null);
        shown.Window.KeyRelease(Key.T, ctrlAlt, PhysicalKey.T, null);
        shown.Window.KeyRelease(Key.RightAlt, RawInputModifiers.Control, PhysicalKey.AltRight, null);
        shown.Window.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.ControlLeft, null);

        shown.Channel.Sent.Should().Equal(
            "press Control_L", "press Alt_R", "press key T 't'", "release key T 't'",
            "release Alt_R", "release Control_L");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxDeadKeySequenceFilteredByX11_SynthesizesPhysicalPressAndReleaseOnKeyUp()
    {
        var shown = Show(KeyboardHost.Linux);

        // Avalonia's X11 XFilterEvent swallows KeyPress for dead_acute (Equal) and the completing E,
        // letting KeyRelease through and raising OnTextInput for the composed character.
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, PhysicalKey.Equal, null);
        shown.Window.KeyPress(Key.None, RawInputModifiers.None, PhysicalKey.None, null);
        shown.Window.KeyTextInput("é");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "e");

        shown.Channel.Sent.Should().Equal(
            "press key Equal '='", "release key Equal '='",
            "press key E 'e'", "release key E 'e'");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxShiftedDeadKey_PreservesShiftAroundSynthesizedPhysicalKey()
    {
        var shown = Show(KeyboardHost.Linux);

        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyRelease(Key.None, RawInputModifiers.Shift, PhysicalKey.Equal, null);
        shown.Window.KeyRelease(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyTextInput("è");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "e");

        shown.Channel.Sent.Should().Equal(
            "press Shift_L",
            "press key Equal '+'", "release key Equal '+'",
            "release Shift_L",
            "press key E 'e'", "release key E 'e'");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxDeadKeyRollover_CompletingKeyReleasedFirst_StillSendsDeadKeyBeforeLetter()
    {
        var pressedDeadKeys = new List<PhysicalKey> { PhysicalKey.Backquote };
        var shown = Show(KeyboardHost.Linux);
        shown.Surface.ReadPressedDeadKeys = () => pressedDeadKeys;

        // Dead '^' (Backquote) down, E down (both filtered by XFilterEvent), then E up BEFORE '^' up.
        shown.Window.KeyTextInput("ê");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "e");
        pressedDeadKeys.Clear();
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, PhysicalKey.Backquote, null);

        shown.Channel.Sent.Should().Equal(
            "press key Backquote '`'", "release key Backquote '`'",
            "press key E 'e'", "release key E 'e'");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxDeadKeyRollover_DeadKeyReleasedFirstWhileLetterStillHeld_SendsDeadKeyThenLetter()
    {
        var pressedDeadKeys = new List<PhysicalKey> { PhysicalKey.Backquote };
        var shown = Show(KeyboardHost.Linux);
        shown.Surface.ReadPressedDeadKeys = () => pressedDeadKeys;

        // Dead '^' down, E down (both filtered), then '^' up first, then E up.
        pressedDeadKeys.Clear();
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, PhysicalKey.Backquote, null);
        shown.Window.KeyTextInput("ê");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "e");

        shown.Channel.Sent.Should().Equal(
            "press key Backquote '`'", "release key Backquote '`'",
            "press key E 'e'", "release key E 'e'");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxDeadKeyRollover_DeadKeyThenShiftAndLetter_FlushesUnshiftedDeadKeyBeforeShift()
    {
        var pressedDeadKeys = new List<PhysicalKey> { PhysicalKey.Backquote };
        var shown = Show(KeyboardHost.Linux);
        shown.Surface.ReadPressedDeadKeys = () => pressedDeadKeys;

        // Dead '^' down (filtered), then Shift down while '^' is still held, then E up, Shift up, '^' up.
        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyTextInput("Ê");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.Shift, PhysicalKey.E, "E");
        shown.Window.KeyRelease(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        pressedDeadKeys.Clear();
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, PhysicalKey.Backquote, null);

        shown.Channel.Sent.Should().Equal(
            "press key Backquote '`'", "release key Backquote '`'",
            "press Shift_L",
            "press key E 'E'", "release key E 'E'",
            "release Shift_L");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxShiftedDeadKeyRollover_ShiftReleasedBeforeDeadKey_FlushesDeadKeyWhileShiftHeld()
    {
        var pressedDeadKeys = new List<PhysicalKey>();
        var shown = Show(KeyboardHost.Linux);
        shown.Surface.ReadPressedDeadKeys = () => pressedDeadKeys;

        // Shift down, dead '=' down (filtered), Shift up BEFORE '=' up, then E up, then '=' up.
        shown.Window.KeyPress(Key.LeftShift, RawInputModifiers.None, PhysicalKey.ShiftLeft, null);
        pressedDeadKeys.Add(PhysicalKey.Equal);
        shown.Window.KeyRelease(Key.LeftShift, RawInputModifiers.Shift, PhysicalKey.ShiftLeft, null);
        shown.Window.KeyTextInput("è");
        shown.Window.KeyRelease(Key.E, RawInputModifiers.None, PhysicalKey.E, "e");
        pressedDeadKeys.Clear();
        shown.Window.KeyRelease(Key.None, RawInputModifiers.None, PhysicalKey.Equal, null);

        shown.Channel.Sent.Should().Equal(
            "press Shift_L",
            "press key Equal '+'", "release key Equal '+'",
            "release Shift_L",
            "press key E 'e'", "release key E 'e'");
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxOverlappingOrdinaryLetters_PreservePressOrder_WithoutReadingDeadKeys()
    {
        var deadKeyQueries = 0;
        var shown = Show(KeyboardHost.Linux);
        shown.Surface.ReadPressedDeadKeys = () => { deadKeyQueries++; return []; };

        shown.Window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        shown.Window.KeyPress(Key.B, RawInputModifiers.None, PhysicalKey.B, "b");
        shown.Window.KeyRelease(Key.B, RawInputModifiers.None, PhysicalKey.B, "b");
        shown.Window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");

        shown.Channel.Sent.Should().Equal(
            "press key A 'a'", "press key B 'b'", "release key B 'b'", "release key A 'a'");
        deadKeyQueries.Should().Be(0);
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LinuxUnheldKeyUpWithControlHeld_DoesNotSynthesizeTap()
    {
        var shown = Show(KeyboardHost.Linux);

        shown.Window.KeyRelease(Key.K, RawInputModifiers.Control, PhysicalKey.K, "k");

        shown.Channel.Sent.Should().BeEmpty();
        shown.Window.Close();
    }

    [AvaloniaFact]
    public void LockKeys_SyncOnFocusAndBeforeFirstKey_NotOnEveryKey_AndNotBeforeLockKeyItself()
    {
        var (window, surface, channel, other) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.KeyboardHost = KeyboardHost.Windows;
        var currentLocks = LockKeys.NumLock;
        surface.ReadLocalLockKeys = () => currentLocks;
        channel.SyncedLocks.Clear();

        // First key after focus syncs once; second key doesn't spam sync.
        window.KeyPress(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");
        window.KeyRelease(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");
        window.KeyPress(Key.NumPad2, RawInputModifiers.None, PhysicalKey.NumPad2, "2");
        window.KeyRelease(Key.NumPad2, RawInputModifiers.None, PhysicalKey.NumPad2, "2");
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock);

        // Toggling CapsLock while unfocused and returning syncs the new state on focus.
        other.Focus();
        currentLocks = LockKeys.NumLock | LockKeys.CapsLock;
        surface.Focus();
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock, LockKeys.NumLock | LockKeys.CapsLock);

        // Pressing NumLock right after focus must not sync again right before the key itself.
        window.KeyPress(Key.NumLock, RawInputModifiers.None, PhysicalKey.NumLock, null);
        window.KeyRelease(Key.NumLock, RawInputModifiers.None, PhysicalKey.NumLock, null);
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock, LockKeys.NumLock | LockKeys.CapsLock);
        window.Close();
    }

    [AvaloniaFact]
    public void LockKeys_SkippedWhenLocalStateCannotBeRead()
    {
        var (window, surface, channel, other) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.ReadLocalLockKeys = () => null;
        channel.SyncedLocks.Clear();

        other.Focus();
        surface.Focus();
        window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");

        channel.SyncedLocks.Should().BeEmpty();
        window.Close();
    }

    [AvaloniaFact]
    public void LockKeys_ResyncOnFirstNumPadKeyAfterNonNumPadKey_AndAfterPointerClick()
    {
        var (window, surface, channel, _) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.KeyboardHost = KeyboardHost.Linux;
        surface.ReadLocalLockKeys = () => LockKeys.NumLock;
        channel.SyncedLocks.Clear();

        // Simulate submitting an xrdp login prompt without ever unfocusing PolyTerm: Enter consumes
        // the initial post-focus sync while xrdp is still on the login dialog.
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock);

        // Next key is a NumPad digit (without clicking or refocusing): re-syncs once before the
        // first NumPad key, not on every digit in the run.
        window.KeyPress(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");
        window.KeyRelease(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");
        window.KeyPress(Key.NumPad2, RawInputModifiers.None, PhysicalKey.NumPad2, "2");
        window.KeyRelease(Key.NumPad2, RawInputModifiers.None, PhysicalKey.NumPad2, "2");
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock, LockKeys.NumLock);

        // Clicking inside the framebuffer while already focused re-arms lock-key sync for the next
        // keystroke (for example after logging into a fresh remote desktop session).
        window.MouseDown(new Point(20, 20), MouseButton.Left);
        window.MouseUp(new Point(20, 20), MouseButton.Left);
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock, LockKeys.NumLock);

        window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "a");
        channel.SyncedLocks.Should().Equal(LockKeys.NumLock, LockKeys.NumLock, LockKeys.NumLock);
        window.Close();
    }

    [AvaloniaFact]
    public void UnicodeMode_NeverSyncsLockKeys()
    {
        var (window, surface, channel, other) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Unicode);
        surface.KeyboardHost = KeyboardHost.Linux;
        surface.ReadLocalLockKeys = () => LockKeys.CapsLock | LockKeys.NumLock;
        channel.SyncedLocks.Clear();

        other.Focus();
        surface.Focus();
        window.MouseDown(new Point(20, 20), MouseButton.Left);
        window.MouseUp(new Point(20, 20), MouseButton.Left);
        window.KeyPress(Key.A, RawInputModifiers.None, PhysicalKey.A, "A");
        window.KeyTextInput("A");
        window.KeyRelease(Key.A, RawInputModifiers.None, PhysicalKey.A, "A");
        window.KeyPress(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");
        window.KeyTextInput("1");
        window.KeyRelease(Key.NumPad1, RawInputModifiers.None, PhysicalKey.NumPad1, "1");

        channel.SyncedLocks.Should().BeEmpty();
        window.Close();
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

    private sealed record Shown(Window Window, FramebufferSurface Surface, Button Other,
        FramebufferSurfaceInputTests.RecordingChannel Channel, List<bool> Handled);

    private static Shown Show(KeyboardHost host)
    {
        var (window, surface, channel, other) = FramebufferSurfaceInputTests.Show(FramebufferKeyboardMode.Scancode);
        surface.KeyboardHost = host;
        surface.ReadMessageTime = () => 1000;
        surface.ReadPressedDeadKeys = () => [];
        var handled = new List<bool>();
        window.AddHandler(InputElement.KeyDownEvent, (_, e) => handled.Add(e.Handled),
            RoutingStrategies.Bubble, handledEventsToo: true);
        return new Shown(window, surface, other, channel, handled);
    }
}
