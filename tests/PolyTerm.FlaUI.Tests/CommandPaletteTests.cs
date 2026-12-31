using System.Runtime.InteropServices;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.FlaUI.Tests;

/// <summary>
/// Covers opening, filtering and running a command from the command palette (Ctrl+Shift+P → type → Enter) in
/// the real app, keyboard only (see <see cref="KeyboardUiActions"/>). It runs "New Local Shell", which needs
/// no server and no other dialog, and shows as a new tab.
/// </summary>
public sealed class CommandPaletteTests : PolyTermUiTest, IClassFixture<PolyTermAppFixture>
{
    private readonly PolyTermAppFixture _fixture;

    public CommandPaletteTests(PolyTermAppFixture fixture) : base(fixture) => _fixture = fixture;

    [Fact]
    public void OpenFilterAndRun_NewLocalShell_OpensARealNewTab()
    {
        var handle = _fixture.MainWindow.Properties.NativeWindowHandle.Value;
        Win32ForceForeground.Apply(handle);
        Thread.Sleep(300);

        var tabControl = _fixture.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SessionTabControl"))
            ?? throw new InvalidOperationException("SessionTabControl not found.");
        // Matched by ControlType, not by displayed text - a tab's title reflects
        // SessionTabViewModel.Title, which a real, live shell overrides via its own OSC 0/2 title
        // sequence once ConPTY relays it, so it won't stay "Local Shell" for long (confirmed: a
        // freshly-started cmd.exe/powershell.exe here immediately retitles its tab to its own
        // executable path - see issue #23/#2's ConPTY fix).
        var tabsBefore = TryFindDescendant(tabControl, cf => cf.ByControlType(ControlType.TabItem)) is null;
        tabsBefore.Should().BeTrue("no session tab should exist yet at the start of this test");

        // MainWindow.OnKeyDown only sees this key combo if *something* inside the window already has
        // real input focus — bringing the window itself to the foreground isn't enough. Focusing a
        // known control via UIA first (same technique KeyboardDiagnosticTests already relies on)
        // establishes that without needing a mouse click.
        var quickConnectInput = _fixture.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("QuickConnectInput"))
            ?? throw new InvalidOperationException("QuickConnectInput not found by AutomationId.");
        quickConnectInput.Focus();
        Thread.Sleep(200);

        // Ctrl+Shift+P, holding the modifiers down around the key: Keyboard.TypeSimultaneously, which presses
        // and releases all three at once, didn't always register. Sent again if the palette doesn't appear,
        // because on a busy CI runner a keystroke is sometimes lost. UIA reports the palette as a descendant
        // of MainWindow, not as a top-level window.
        AutomationElement? paletteElement = null;
        for (var attempt = 0; attempt < 3 && paletteElement is null; attempt++)
        {
            using (Keyboard.Pressing(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT))
            {
                Thread.Sleep(150);
                Keyboard.Type(VirtualKeyShort.KEY_P);
                Thread.Sleep(150);
            }
            Thread.Sleep(500);

            var attemptDeadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < attemptDeadline)
            {
                paletteElement = TryFindDescendant(_fixture.MainWindow,
                    cf => cf.ByControlType(ControlType.Window).And(cf.ByName("Command Palette")));
                if (paletteElement is not null) break;
                Thread.Sleep(200);
            }
        }
        paletteElement.Should().NotBeNull("Ctrl+Shift+P should open the command palette window (tried up to 3 times)");
        var paletteWindow = paletteElement!.AsWindow();

        var searchBox = paletteWindow.FindFirstDescendant(cf => cf.ByAutomationId("CommandPaletteSearchBox"))?.AsTextBox()
            ?? throw new InvalidOperationException("CommandPaletteSearchBox not found by AutomationId.");
        searchBox.Focus();
        Thread.Sleep(200);

        // Narrow enough that "New Local Shell" is the only/top match, matching how a real user filters.
        Keyboard.Type("local shell");
        Thread.Sleep(300);
        searchBox.Text.Should().Contain("local shell", "typed filter text should land in the palette's search box");

        Keyboard.Type(VirtualKeyShort.RETURN);
        Thread.Sleep(500);

        var closeDeadline = DateTime.UtcNow.AddSeconds(10);
        var stillOpen = true;
        while (DateTime.UtcNow < closeDeadline)
        {
            stillOpen = TryFindDescendant(_fixture.MainWindow,
                cf => cf.ByControlType(ControlType.Window).And(cf.ByName("Command Palette"))) is not null;
            if (!stillOpen) break;
            Thread.Sleep(200);
        }
        stillOpen.Should().BeFalse("Enter should confirm the selection and close the palette");

        AutomationElement? newTab = null;
        var runDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < runDeadline)
        {
            newTab = TryFindDescendant(tabControl, cf => cf.ByControlType(ControlType.TabItem));
            if (newTab is not null) break;
            Thread.Sleep(200);
        }
        newTab.Should().NotBeNull("running 'New Local Shell' from the palette should have opened a real new tab");
    }

    /// <summary>
    /// UI Automation's underlying COM calls (<c>IUIAutomationElement.FindAll</c> etc.) are documented to
    /// occasionally time out transiently under normal conditions, independent of anything this test does
    /// — confirmed directly: an early version of this test crashed outright on the very first polling
    /// attempt with a raw <see cref="COMException"/> (0x80131505). Retrying on the next poll tick instead
    /// of failing the whole test on one transient timeout is the correct fix, not a symptom to chase.
    /// </summary>
    private static AutomationElement? TryFindDescendant(AutomationElement root, Func<ConditionFactory, ConditionBase> condition)
    {
        try { return root.FindFirstDescendant(condition); }
        catch (COMException) { return null; }
    }
}
