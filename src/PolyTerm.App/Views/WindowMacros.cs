using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;
using PolyTerm.App.Macros;
using PolyTerm.App.Surfaces.Terminal;
using PolyTerm.App.ViewModels;

namespace PolyTerm.App.Views;

/// <summary>Sending macros to the main window's sessions, from an action or from the Macros window.</summary>
/// <param name="window">The main window, which the Macros window opens over.</param>
internal sealed class WindowMacros(Window window)
{
    /// <summary>Sends a macro to the broadcast's target while broadcast is on, otherwise to the active session.</summary>
    internal async Task RunMacroAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (vm.BroadcastEnabled)
            await BroadcastMacroAsync(vm, macro);
        else
            await SendMacroToActiveSessionAsync(vm, macro);

        // Return focus to the active tab's surface (terminal, remote desktop or web) — or clear focus if none can
        // take it — so subsequent typing or Space/Enter never re-triggers the toolbar button that was just clicked.
        Dispatcher.UIThread.Post(() => WindowFocus.FocusActiveSurface(window), DispatcherPriority.Input);
    }

    /// <summary>
    /// Opens the non-modal Macros window, wiring its run/broadcast delegates to the active tab
    /// and the existing broadcast pipeline. Variables always expand against whichever tab is
    /// active at the moment a macro is run, not whichever was active when this window was opened.
    /// </summary>
    internal void OpenMacrosWindow()
    {
        if (window.DataContext is not MainViewModel vm) return;

        var macrosVm = new MacrosViewModel(MacroStore.Load(), MacroStore.Save)
        {
            SendToActiveSessionAsync = macro => SendMacroToActiveSessionAsync(vm, macro),
            BroadcastAsync           = macro => BroadcastMacroAsync(vm, macro),
        };

        new MacrosWindow { DataContext = macrosVm }.Show(window);
    }

    private static string ExpandMacroText(MainViewModel vm, MacroDefinition macro)
    {
        var text = MacroExpander.Expand(macro.Body, vm.ActiveTab?.Profile, vm.ActiveTab?.Title, vm.ActiveTab?.LoginUsername);
        return macro.AppendEnter ? text + "\r" : text;
    }

    private static async Task<bool> SendMacroToActiveSessionAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (vm.ActiveTab?.Terminal is not { } terminal) return false;
        var text = ExpandMacroText(vm, macro);
        var data = Encoding.UTF8.GetBytes(text);
        await terminal.SendInputAsync(data);
        TerminalInput.NoteSent(terminal, data);
        return true;
    }

    private static async Task<bool> BroadcastMacroAsync(MainViewModel vm, MacroDefinition macro)
    {
        if (!vm.BroadcastEnabled || vm.BroadcastTarget.Sessions().Count == 0) return false;
        var text = ExpandMacroText(vm, macro);
        await vm.BroadcastCommand.ExecuteAsync(text);
        return true;
    }
}
