using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Selection;
using Avalonia.Input;

namespace PolyTerm.App.Views;

/// <summary>
/// Makes the first arrow key in any right-click or drop-down menu start from the menu's end, not from the entry
/// used last time (issue #732). Avalonia clears a menu's selected entry when it closes, but not the selection's
/// anchor, and an arrow key moves from the anchor while no entry has the focus.
/// </summary>
/// <remarks>
/// A class handler, so it covers every menu in the app, Avalonia's own text box menu included. It runs before the
/// menu's own key handling. A key that comes from the menu itself, not from an entry, means no entry has the focus.
/// Submenus don't need it: opening one from the keyboard always goes to its first entry.
/// </remarks>
internal static class MenuKeyboardStart
{
    static MenuKeyboardStart() => InputElement.KeyDownEvent.AddClassHandler<MenuBase>((menu, e) =>
    {
        if (ReferenceEquals(e.Source, menu)) SelectionOf(menu).AnchorIndex = -1;
    });

    /// <summary>Starts it for the whole app. Calling it again does nothing.</summary>
    public static void Register() { }

    /// <summary>The menu's selection, which Avalonia keeps protected. Nothing public sets the anchor.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_Selection")]
    private static extern ISelectionModel SelectionOf(SelectingItemsControl menu);
}
