using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Exceptions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PolyTerm.FlaUI.Tests;

/// <summary>
/// Drives PolyTerm's UI in FlaUI tests with the keyboard only, because simulated mouse clicks don't reach
/// Avalonia's <c>Click</c> handlers here (see <see cref="MainWindowTests"/>'s skipped test). Two ways work:
/// <list type="bullet">
/// <item>Top-level menu navigation via real synthetic key events: UIA <c>.Focus()</c> on a top-level
/// <see cref="MenuItem"/> (e.g. "File") + <c>Enter</c> opens it, then real <c>Down</c> arrow key
/// presses (not UIA focus calls — those don't move the menu's own internal highlight) move the
/// highlight, and <c>Enter</c> executes whatever is currently highlighted.</item>
/// <item>Plain (non-menu) buttons: UIA <c>.Focus()</c> to give the control real keyboard focus, then a
/// synthetic <c>Space</c> keypress fires <c>Click</c> — unlike <see cref="MenuItem"/>, an ordinary
/// <see cref="Button"/> in a plain Window has no separate "highlighted vs. focused" split, so UIA focus
/// alone is sufficient here.</item>
/// </list>
/// A further gotcha applies to both: windows opened from within PolyTerm (New Connection, Tunnels,
/// Macros, the Command Palette, etc.) are reported by UIA as *descendants* of their owner window, not as
/// sibling top-level windows — <c>Application.GetAllTopLevelWindows</c> never finds them regardless of
/// how they were opened. Search the owner's own descendants instead (<see cref="WaitForOwnedWindow"/>).
/// </summary>
internal static class KeyboardUiActions
{
    /// <summary>
    /// Opens a top-level menu (e.g. "File") and executes the item <paramref name="downPresses"/> steps
    /// below the menu's default highlight (0 = the first item). Real end-to-end keyboard interaction:
    /// UIA focus is only used to reach the top-level menu itself, not the leaf item. When
    /// <paramref name="submenuDownPresses"/> is non-null, the item reached by <paramref name="downPresses"/>
    /// is expected to itself have a submenu (e.g. File &gt; New Connection) — <c>Right</c> opens it
    /// (landing the highlight on its first child, ground-truthed the same way top-level Down navigation
    /// was), then <c>Down</c> moves that many steps further before the final <c>Enter</c> executes.
    /// </summary>
    public static void ActivateTopMenuItem(Window mainWindow, string topMenuName, int downPresses, int? submenuDownPresses = null)
    {
        var topMenu = mainWindow.FindFirstDescendant(cf => cf.ByName(topMenuName))
            ?? throw new InvalidOperationException($"Top-level menu '{topMenuName}' not found.");
        topMenu.Focus();
        Thread.Sleep(350);
        Keyboard.Type(VirtualKeyShort.RETURN);
        Thread.Sleep(400);

        for (var i = 0; i < downPresses; i++)
        {
            Keyboard.Type(VirtualKeyShort.DOWN);
            Thread.Sleep(250);
        }

        if (submenuDownPresses is { } subDown)
        {
            Keyboard.Type(VirtualKeyShort.RIGHT);
            Thread.Sleep(300);
            for (var i = 0; i < subDown; i++)
            {
                Keyboard.Type(VirtualKeyShort.DOWN);
                Thread.Sleep(250);
            }
        }

        Keyboard.Type(VirtualKeyShort.RETURN);
        Thread.Sleep(400);
    }

    /// <summary>
    /// Combines <see cref="ActivateTopMenuItem"/> with <see cref="WaitForOwnedWindow"/>, retrying the
    /// whole menu action (not just waiting longer for one attempt) if the resulting window doesn't
    /// appear within <paramref name="perAttemptTimeout"/>: on a busy CI runner a keystroke is sometimes lost.
    /// <paramref name="expectedTitle"/>/<paramref name="expectedTitlePrefix"/> are passed straight to
    /// <see cref="WaitForOwnedWindow"/>; give one whenever the title is known.
    /// </summary>
    public static Window ActivateTopMenuItemAndWaitForWindow(Window mainWindow, string topMenuName, int downPresses,
        int maxAttempts = 3, TimeSpan? perAttemptTimeout = null, int? submenuDownPresses = null,
        string? expectedTitle = null, string? expectedTitlePrefix = null)
    {
        var timeout = perAttemptTimeout ?? TimeSpan.FromSeconds(10);
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            ActivateTopMenuItem(mainWindow, topMenuName, downPresses, submenuDownPresses);
            try
            {
                return WaitForOwnedWindow(mainWindow, timeout, expectedTitle, expectedTitlePrefix);
            }
            catch (TimeoutException) when (attempt < maxAttempts - 1)
            {
                // fall through and retry the menu action itself
            }
        }
        return WaitForOwnedWindow(mainWindow, timeout, expectedTitle, expectedTitlePrefix);
    }

    /// <summary>Gives <paramref name="button"/> real keyboard focus via UIA, then fires its
    /// <c>Click</c> handler with a synthetic <c>Space</c> keypress.</summary>
    public static void ActivateButton(Button button)
    {
        button.Focus();
        Thread.Sleep(200);
        Keyboard.Type(VirtualKeyShort.SPACE);
        Thread.Sleep(400);
    }

    /// <summary>
    /// Finds a <see cref="Button"/> by its accessible name under <paramref name="root"/> and activates
    /// it. Presses <c>Tab</c> until it gets there if setting the focus through UIA throws, as it always does
    /// (<c>DISP_E_MEMBERNOTFOUND</c>) for the buttons of a non-modal window such as <c>MacrosWindow</c>.
    /// </summary>
    public static void ActivateButtonByName(AutomationElement root, string name)
    {
        var button = root.FindFirstDescendant(cf => cf.ByName(name))?.AsButton()
            ?? throw new InvalidOperationException($"Button '{name}' not found.");
        try
        {
            ActivateButton(button);
            Console.WriteLine($"ActivateButtonByName('{name}'): direct-Invoke path.");
            return;
        }
        catch (COMException ex)
        {
            Console.WriteLine($"ActivateButtonByName('{name}'): direct-Invoke path threw {ex.GetType().Name} ({ex.Message}), falling back to Tab-cycling.");
        }

        for (var i = 0; i < 15; i++)
        {
            var focused = root.FindAllDescendants().FirstOrDefault(el => el.Properties.HasKeyboardFocus.ValueOrDefault);
            if (focused?.Name == name)
            {
                Keyboard.Type(VirtualKeyShort.SPACE);
                Thread.Sleep(400);
                Console.WriteLine($"ActivateButtonByName('{name}'): Tab-cycling path, reached after {i + 1} Tab press(es).");
                return;
            }
            Keyboard.Type(VirtualKeyShort.TAB);
            Thread.Sleep(200);
        }
        throw new InvalidOperationException($"Could not reach button '{name}' via Tab-key cycling after 15 attempts.");
    }

    /// <summary>How <see cref="CloseDialog"/> got a dialog closed, if it did.</summary>
    public enum DialogCloseOutcome
    {
        /// <summary>The requested button closed it (first try or a retry).</summary>
        ClosedByButton,
        /// <summary>The button never closed it; the Escape fallback did.</summary>
        ClosedByEscape,
        /// <summary>Neither the button nor Escape closed it.</summary>
        StillOpen,
    }

    /// <summary>
    /// Closes <paramref name="dialog"/> with its <paramref name="buttonName"/> button and confirms that
    /// <em>this</em> dialog went away (its own HWND, not "no owned windows at all"), retrying the way
    /// <see cref="ActivateTopMenuItemAndWaitForWindow"/> already retries opening one (issue #203).
    /// <para>
    /// A single activation is one synthetic <c>Space</c>, which on a busy machine occasionally lands
    /// elsewhere, such as the control that had focus a moment earlier. So:
    /// activate, wait up to <paramref name="perAttemptTimeout"/> (default 3s) for the dialog to go, and
    /// if it's still there re-assert foreground on the dialog itself and try again
    /// (<paramref name="buttonAttempts"/> times in all). Then fall back to <c>Escape</c>, which every
    /// PolyTerm dialog maps to its Cancel button via <c>IsCancel</c>; it's sent twice, since the first
    /// one may only close an open ComboBox dropdown.
    /// </para>
    /// <para>
    /// Only for buttons that are safe to press twice - Cancel/Close. A Save that's still running when
    /// the per-attempt timeout ends would be submitted again, and an Escape fallback turns it into a
    /// cancel.
    /// </para>
    /// Returns how it closed, so a test that's about the button itself can insist on
    /// <see cref="DialogCloseOutcome.ClosedByButton"/>; one that just needs the dialog gone can accept
    /// either closed outcome.
    /// </summary>
    public static DialogCloseOutcome CloseDialog(Window dialog, string buttonName = "Cancel",
        int buttonAttempts = 2, TimeSpan? perAttemptTimeout = null)
    {
        var timeout = perAttemptTimeout ?? TimeSpan.FromSeconds(3);
        var hwnd = dialog.Properties.NativeWindowHandle.ValueOrDefault;
        var title = SafeTitle(dialog);

        for (var attempt = 1; attempt <= buttonAttempts; attempt++)
        {
            if (attempt > 1)
            {
                Console.WriteLine($"CloseDialog('{title}', '{buttonName}'): still open after attempt {attempt - 1}, re-focusing the dialog and retrying.");
                FocusDialog(dialog, hwnd);
            }

            try
            {
                ActivateButtonByName(dialog, buttonName);
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException or ElementNotAvailableException)
            {
                // Most likely the previous attempt's keystroke landed after all and the dialog closed
                // while this one was looking for the button - the check below settles it either way.
                Console.WriteLine($"CloseDialog('{title}', '{buttonName}'): activation attempt {attempt} threw {ex.GetType().Name} ({ex.Message}).");
            }

            if (WaitForDialogToClose(dialog, hwnd, timeout))
            {
                if (attempt > 1) Console.WriteLine($"CloseDialog('{title}', '{buttonName}'): closed on attempt {attempt}.");
                return DialogCloseOutcome.ClosedByButton;
            }
        }

        for (var escape = 1; escape <= 2; escape++)
        {
            Console.WriteLine($"CloseDialog('{title}', '{buttonName}'): button didn't close it, sending Escape ({escape}/2).");
            FocusDialog(dialog, hwnd);
            Keyboard.Type(VirtualKeyShort.ESCAPE);
            if (WaitForDialogToClose(dialog, hwnd, timeout)) return DialogCloseOutcome.ClosedByEscape;
        }

        Console.WriteLine($"CloseDialog('{title}', '{buttonName}'): still open after {buttonAttempts} button attempt(s) and Escape.");
        return DialogCloseOutcome.StillOpen;
    }

    /// <summary>True once <paramref name="dialog"/> itself has closed. Uses its HWND where UIA reported
    /// one (Avalonia gives every window, owned or not, its own), else the UIA element's availability.</summary>
    public static bool IsDialogClosed(Window dialog, nint hwnd)
    {
        if (hwnd != 0) return !Win32ForceForeground.IsOpen(hwnd);
        try { return !dialog.IsAvailable; }
        catch (COMException) { return false; } // transient UIA timeout - not evidence either way
    }

    private static bool WaitForDialogToClose(Window dialog, nint hwnd, TimeSpan timeout) =>
        SpinWait.SpinUntil(() => IsDialogClosed(dialog, hwnd), timeout);

    /// <summary>
    /// Waits up to <paramref name="timeout"/> for <paramref name="dialog"/> <em>itself</em> to close -
    /// for buttons <see cref="CloseDialog"/> mustn't retry (Save, OK). Checks that this dialog went away,
    /// not that the owner has no windows at all, so an unrelated window open at the same time can't
    /// fail the check (issue #204).
    /// </summary>
    public static bool WaitUntilClosed(Window dialog, TimeSpan timeout)
    {
        nint hwnd;
        try { hwnd = dialog.Properties.NativeWindowHandle.ValueOrDefault; }
        catch (ElementNotAvailableException) { return true; } // already gone
        catch (COMException) { hwnd = 0; }                     // transient; fall back to IsAvailable
        return WaitForDialogToClose(dialog, hwnd, timeout);
    }

    private static void FocusDialog(Window dialog, nint hwnd)
    {
        try
        {
            if (hwnd != 0) Win32ForceForeground.Apply(hwnd);
            else dialog.Focus();
        }
        catch (Exception ex) when (ex is COMException or ElementNotAvailableException)
        {
            // It may have just closed; the caller's close check runs next.
        }
        Thread.Sleep(200);
    }

    private static string SafeTitle(Window dialog)
    {
        try { return dialog.Title; }
        catch (Exception ex) when (ex is COMException or ElementNotAvailableException) { return "?"; }
    }

    /// <summary>
    /// Waits for a window PolyTerm opened as a descendant of <paramref name="owner"/> to appear in the
    /// UIA tree (see this class's own doc comment for why it isn't a top-level sibling window) and
    /// returns it. Owned dialogs aren't always direct UIA children of their owner, so this looks at every
    /// descendant.
    /// <para/>
    /// When <paramref name="expectedTitle"/> is given, any other window is skipped: these tests' keystrokes
    /// sometimes open one by accident, such as Quick Connect (Ctrl+Shift+K).
    /// <paramref name="expectedTitlePrefix"/> does the same for a window whose title varies, such as
    /// New Connection's "New SSH" / "New RDP" (it follows the selected protocol).
    /// </summary>
    public static Window WaitForOwnedWindow(AutomationElement owner, TimeSpan timeout, string? expectedTitle = null,
        string? expectedTitlePrefix = null)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var found = expectedTitle is not null
                ? TryFindFirst(owner, cf => cf.ByControlType(ControlType.Window).And(cf.ByName(expectedTitle)))
                : expectedTitlePrefix is not null
                    ? TryFindAll(owner, cf => cf.ByControlType(ControlType.Window))
                        .FirstOrDefault(w => w.Name?.StartsWith(expectedTitlePrefix, StringComparison.Ordinal) == true)
                    : TryFindFirst(owner, cf => cf.ByControlType(ControlType.Window));
            if (found is not null) return found.AsWindow();
            Thread.Sleep(300);
        }
        var what = expectedTitle is not null ? $"titled '{expectedTitle}' "
            : expectedTitlePrefix is not null ? $"with a title starting '{expectedTitlePrefix}' "
            : "";
        throw new TimeoutException($"No owned window {what}appeared under '{owner.Name}' within {timeout}.");
    }

    /// <summary>True when <paramref name="owner"/> has no owned windows at all. For "my dialog
    /// closed", use <see cref="WaitUntilClosed"/> or <see cref="CloseDialog"/> instead; this is only for
    /// asserting that nothing (an error dialog, say) opened.</summary>
    public static bool NoOwnedWindowRemains(AutomationElement owner) =>
        TryFindFirst(owner, cf => cf.ByControlType(ControlType.Window)) is null;

    /// <summary>
    /// UI Automation's underlying COM calls occasionally time out transiently, independent of anything
    /// the test does — confirmed directly in this project (see <c>CommandPaletteTests</c>'s own doc
    /// comment: an early version crashed outright on the first polling attempt with a raw
    /// <see cref="COMException"/> 0x80131505). Swallow and retry on the next poll tick instead of
    /// failing the whole test on one transient timeout.
    /// </summary>
    public static AutomationElement? TryFindFirst(AutomationElement root, Func<ConditionFactory, ConditionBase> condition)
    {
        try { return root.FindFirstDescendant(condition); }
        catch (COMException) { return null; }
    }

    /// <summary><see cref="TryFindFirst"/>'s counterpart for every match: empty on a transient UIA
    /// timeout, so callers just poll again.</summary>
    public static AutomationElement[] TryFindAll(AutomationElement root, Func<ConditionFactory, ConditionBase> condition)
    {
        try { return root.FindAllDescendants(condition); }
        catch (COMException) { return []; }
    }

    /// <summary>
    /// Finds a descendant by <paramref name="automationId"/>, retrying for up to
    /// <paramref name="timeout"/> (default 5s) rather than a single immediate lookup — covers the window-
    /// appeared-before-its-children-finished-rendering race: a dialog's <see cref="ControlType.Window"/>
    /// can land in the UIA tree a beat before Avalonia has finished laying out and exposing its content,
    /// so grabbing a control right after <see cref="ActivateTopMenuItemAndWaitForWindow"/> or
    /// <see cref="WaitForOwnedWindow"/> returns can occasionally miss it (confirmed in CI:
    /// "ProtocolComboBox not found" immediately after the New Connection dialog appeared).
    /// </summary>
    public static AutomationElement FindDescendantByAutomationId(AutomationElement root, string automationId, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(5));
        AutomationElement? found = null;
        while (DateTime.UtcNow < deadline)
        {
            found = TryFindFirst(root, cf => cf.ByAutomationId(automationId));
            if (found is not null) return found;
            Thread.Sleep(200);
        }
        throw new InvalidOperationException($"'{automationId}' not found under '{root.Name}' within {timeout ?? TimeSpan.FromSeconds(5)}.");
    }

    /// <summary>
    /// Returns a closed <see cref="ComboBox"/>'s selected item as displayed, from the
    /// <see cref="ControlType.Text"/> element inside it: under Avalonia 12, <see cref="ComboBox.SelectedItem"/>
    /// is always empty.
    /// </summary>
    public static string? GetComboBoxDisplayedText(ComboBox combo) =>
        combo.FindAllDescendants().FirstOrDefault(d => d.ControlType == ControlType.Text)?.Name;
}
