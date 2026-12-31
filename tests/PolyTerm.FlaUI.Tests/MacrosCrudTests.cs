using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.FlaUI.Tests;

/// <summary>
/// Covers adding and saving a macro in the real app's Macros window, keyboard only (see
/// <see cref="KeyboardUiActions"/>).
/// </summary>
public sealed class MacrosCrudTests : PolyTermUiTest, IClassFixture<PolyTermAppFixture>
{
    private readonly PolyTermAppFixture _fixture;
    public MacrosCrudTests(PolyTermAppFixture fixture) : base(fixture) => _fixture = fixture;

    [Fact]
    public void AddMacro_ThenSave_AppearsInTheMacrosList()
    {
        var handle = _fixture.MainWindow.Properties.NativeWindowHandle.Value;
        Win32ForceForeground.Apply(handle);
        Thread.Sleep(300);

        // The "_Macros" top menu has exactly one item ("_Manage Macros…"), auto-highlighted by default
        // when the menu opens - 0 Downs, straight to Enter (matches the ground-truthed File-menu
        // behavior: the first item is always pre-highlighted).
        var macrosWindow = KeyboardUiActions.ActivateTopMenuItemAndWaitForWindow(_fixture.MainWindow, "Macros", downPresses: 0, expectedTitle: "Macros");
        macrosWindow.Title.Should().Be("Macros");
        Win32ForceForeground.Apply(macrosWindow.Properties.NativeWindowHandle.Value);
        Thread.Sleep(300);

        var listBoxBefore = macrosWindow.FindFirstDescendant(cf => cf.ByControlType(ControlType.List));
        var itemsBefore = listBoxBefore?.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).Length ?? 0;
        itemsBefore.Should().Be(0, "a fresh, isolated macros.json should start with no macros configured");

        KeyboardUiActions.ActivateButtonByName(macrosWindow, "+ Macro");

        var editDialog = KeyboardUiActions.WaitForOwnedWindow(macrosWindow, TimeSpan.FromSeconds(10), expectedTitle: "Add Macro");
        editDialog.Title.Should().Be("Add Macro");

        var nameBox = editDialog.FindFirstDescendant(cf => cf.ByAutomationId("MacroNameInput"))?.AsTextBox()
            ?? throw new InvalidOperationException("MacroNameInput not found.");
        nameBox.Focus();
        Thread.Sleep(150);
        Keyboard.Type("show-uptime");
        Thread.Sleep(150);

        var bodyBox = editDialog.FindFirstDescendant(cf => cf.ByAutomationId("MacroBodyInput"))?.AsTextBox()
            ?? throw new InvalidOperationException("MacroBodyInput not found.");
        bodyBox.Focus();
        Thread.Sleep(150);
        Keyboard.Type("uptime");
        Thread.Sleep(150);

        nameBox.Text.Should().Be("show-uptime");
        bodyBox.Text.Should().Be("uptime");

        KeyboardUiActions.ActivateButtonByName(editDialog, "Save");

        var editDialogClosed = KeyboardUiActions.WaitUntilClosed(editDialog, TimeSpan.FromSeconds(10));
        editDialogClosed.Should().BeTrue("Save should close the Add Macro dialog");

        var addedName = KeyboardUiActions.TryFindFirst(macrosWindow, cf => cf.ByText("show-uptime"));
        addedName.Should().NotBeNull("the newly added macro should appear in the Macros list by name");
        var addedBody = KeyboardUiActions.TryFindFirst(macrosWindow, cf => cf.ByText("uptime"));
        addedBody.Should().NotBeNull("the newly added macro's body should also be shown in the list");

        KeyboardUiActions.CloseDialog(macrosWindow, "Close").Should().NotBe(KeyboardUiActions.DialogCloseOutcome.StillOpen,
            "Close should close the Macros window");
    }
}
