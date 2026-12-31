using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using AwesomeAssertions;
using Xunit;

namespace PolyTerm.FlaUI.Tests;

/// <summary>Real native-window UI automation against the actual, already-built <c>PolyTerm.exe</c>.</summary>
public sealed class MainWindowTests : PolyTermUiTest, IClassFixture<PolyTermAppFixture>
{
    private readonly PolyTermAppFixture _fixture;

    public MainWindowTests(PolyTermAppFixture fixture) : base(fixture) => _fixture = fixture;

    [Fact]
    public void Launch_ShowsTheRealMainWindow_WithExpectedTitleAndRibbon()
    {
        _fixture.MainWindow.Title.Should().Be("PolyTerm");

        var newConnectionButton = _fixture.MainWindow.FindFirstDescendant(
            cf => cf.ByAutomationId("NewConnectionButton"));
        newConnectionButton.Should().NotBeNull("the ribbon's New Connection button should be findable by its AutomationId");

        var tabControl = _fixture.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("SessionTabControl"));
        tabControl.Should().NotBeNull("the session TabControl should be findable by its AutomationId");
    }

    /// <summary>
    /// Skipped, because simulated mouse clicks don't reach Avalonia's <c>Click</c> handlers here, though simulated
    /// keys do (<see cref="KeyboardDiagnosticTests"/>). Tried with PolyTerm in the foreground and the pointer
    /// over the button: <c>SendInput</c>, <c>PostMessage</c> with and without <c>WM_MOUSEMOVE</c> first, and
    /// UIA's Invoke. What was checked is in docs/testing.md. The cause isn't known.
    /// </summary>
    [Fact(Skip = "Simulated mouse clicks don't reach Avalonia's Click handlers here, though simulated keys do. See docs/testing.md. Still so under Avalonia 12.1.0 (issue #27).")]
    public void NewConnectionButton_PhysicalClick_OpensARealNewWindow_ThenCancelClosesIt()
    {
        Win32ForceForeground.Apply(_fixture.MainWindow.Properties.NativeWindowHandle.Value);
        Thread.Sleep(300);

        var windowsBefore = _fixture.App.GetAllTopLevelWindows(_fixture.Automation).Length;

        var button = _fixture.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("NewConnectionButton"))
            ?? throw new InvalidOperationException("NewConnectionButton not found.");
        Mouse.Click(button.GetClickablePoint());

        Window? newWindow = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var windows = _fixture.App.GetAllTopLevelWindows(_fixture.Automation);
            if (windows.Length > windowsBefore)
            {
                newWindow = windows.First(w => w.Title != "PolyTerm");
                break;
            }
            Thread.Sleep(200);
        }

        newWindow.Should().NotBeNull("a real New Connection window should have opened after the physical click");

        var cancelButton = newWindow!.FindFirstDescendant(cf => cf.ByName("Cancel"))
            ?? throw new InvalidOperationException("Cancel button not found on the New Connection window.");
        Mouse.Click(cancelButton.GetClickablePoint());
    }
}
