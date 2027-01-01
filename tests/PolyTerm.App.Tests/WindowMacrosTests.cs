using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using AwesomeAssertions;
using PolyTerm.App.Actions;
using PolyTerm.App.Macros;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;
using PolyTerm.App.Views;
using PolyTerm.Engine;
using Xunit;

namespace PolyTerm.App.Tests;

/// <summary>
/// Sending a macro from the real main window, to the active session or a broadcast, and where typing goes after it. The
/// macros are in a file, so POLYTERM_DATA_DIR points at a temporary directory for the duration.
/// </summary>
[Collection("AppSettings")]
public sealed class WindowMacrosTests : IDisposable
{
    private static readonly MacroDefinition s_greet = new() { Name = "greet", Body = "echo {{name}}" };
    private static readonly MacroDefinition s_stop = new() { Name = "stop", Body = "\u0003", AppendEnter = false };

    private readonly Dictionary<string, JsonElement>? _originalToolbars = App.Settings.Toolbars;
    private readonly string? _originalDataDir = Environment.GetEnvironmentVariable("POLYTERM_DATA_DIR");
    private readonly string _dataDir = Directory.CreateTempSubdirectory("polyterm-window-macros-").FullName;

    public WindowMacrosTests()
    {
        Environment.SetEnvironmentVariable("POLYTERM_DATA_DIR", _dataDir);
        // Written here and not with MacroStore.Save, which tells every window there is.
        File.WriteAllText(Path.Combine(_dataDir, "macros.json"), JsonSerializer.Serialize(new[] { s_greet, s_stop }));
        App.Settings.Toolbars = null;
        App.Toolbars.SetItems(ToolbarLayoutStore.Main,
            [new("action.macros.run", s_greet.Id.ToString("D"), "greet"), new("action.macros.run", s_stop.Id.ToString("D"), "stop")]);
    }

    public void Dispose()
    {
        App.Settings.Toolbars = _originalToolbars;
        Environment.SetEnvironmentVariable("POLYTERM_DATA_DIR", _originalDataDir);
        Directory.Delete(_dataDir, recursive: true);
    }

    /// <summary>Clicks a macro's button on the toolbar with the mouse, which focuses it.</summary>
    private static void Click(MainWindowHost host, MacroDefinition macro)
    {
        var button = host.Window.FindControl<MainToolbar>("Toolbar")!.GetVisualDescendants().OfType<Button>()
            .Single(b => (b.DataContext as UiAction)?.Parameter == macro.Id.ToString("D"));
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), host.Window)!.Value;
        host.Window.MouseDown(at, MouseButton.Left);
        button.IsFocused.Should().BeTrue();
        host.Window.MouseUp(at, MouseButton.Left);
        host.Settle();
    }

    [AvaloniaFact]
    public void AMacro_GoesToTheActiveSession_WhichThenHasTheKeyboard()
    {
        using var host = new MainWindowHost();
        var (a, b) = (host.OpenTerminal(), host.OpenTerminal());
        host.Vm.ActiveTab = host.Vm.Tabs[0];
        host.Settle();

        Click(host, s_greet);
        host.Window.KeyTextInput("x");

        a.Got.ToString().Should().Be("echo test\rx");
        b.Got.ToString().Should().BeEmpty();
    }

    [AvaloniaFact]
    public void WhileBroadcasting_AMacroGoesToEverySession_AndTypingToTheActiveOne()
    {
        using var host = new MainWindowHost();
        var (a, b) = (host.OpenTerminal(), host.OpenTerminal());
        host.Vm.BroadcastEnabled = true;
        host.Settle();

        Click(host, s_greet);
        host.Window.KeyTextInput("x");

        a.Got.ToString().Should().Be("echo test\r");
        b.Got.ToString().Should().Be("echo test\rx");
    }

    /// <summary>An agent waiting for a command in that terminal needs to know that it was stopped.</summary>
    [AvaloniaFact]
    public void AMacroWithCtrlC_IsNoted_AsIfItWereTyped()
    {
        using var host = new MainWindowHost();
        var terminal = host.OpenTerminal();
        var noted = new List<ITerminalChannel>();
        void Note(ITerminalChannel channel) => noted.Add(channel);
        TerminalInput.CtrlCSent += Note;
        try
        {
            Click(host, s_stop);
        }
        finally
        {
            TerminalInput.CtrlCSent -= Note;
        }

        terminal.Got.ToString().Should().Be("\u0003", "it has no Enter");
        noted.Should().Equal(terminal);
    }

    [AvaloniaFact]
    public void TheMacrosWindow_StaysOpen_AndSendsToWhicheverTabIsActiveThen()
    {
        using var host = new MainWindowHost();
        host.Choose("action.macros.manage");
        var window = host.Window.OwnedWindows.Should().ContainSingle().Subject.Should().BeOfType<MacrosWindow>().Subject;
        window.IsDialog.Should().BeFalse();
        var vm = (MacrosViewModel)window.DataContext!;
        vm.Macros.Select(m => m.Name).Should().Equal("greet", "stop");

        Run(vm.RunAsync);
        vm.Error.Should().Be("No active session to send to.");

        var (a, b) = (host.OpenTerminal(), host.OpenTerminal());
        Run(vm.RunAsync);
        vm.Error.Should().BeNull();
        host.Vm.ActiveTab = host.Vm.Tabs[0];
        Run(vm.RunAsync);
        (a.Got.ToString(), b.Got.ToString()).Should().Be(("echo test\r", "echo test\r"));

        Run(vm.BroadcastMacroAsync);
        vm.Error.Should().StartWith("Broadcast is off");
        host.Vm.BroadcastEnabled = true;
        Run(vm.BroadcastMacroAsync);
        vm.Error.Should().BeNull();
        (a.Got.ToString(), b.Got.ToString()).Should().Be(("echo test\recho test\r", "echo test\recho test\r"));

        void Run(Func<MacroDefinition, Task> send)
        {
            _ = send(vm.Macros[0]);
            host.Settle();
        }
    }
}
