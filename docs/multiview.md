# Multiview

Shows several terminals at once, as tiles, in place of the one terminal the tab area normally shows.

**Multiview** on the toolbar, in the **View** menu or in the command palette turns it on and off. The tab strip stays
above the tiles.

## Which terminals

The bar above the tiles has a picker: **All terminals**, or one [tab group](tab-groups.md).

- **Where it starts:** the active tab's group, or all terminals if that tab has none.
- **It follows the tabs:** tiles are in the order of the tab strip, and come and go as tabs open, close, or join or
  leave the group.
- **If the group goes,** because its last terminal closed or it was ungrouped or joined to another group, multiview turns
  off. It never shows other terminals by itself.
- **Serial consoles are shown.** Remote desktops and web pages aren't. Selecting the tab of one shows it by itself, and
  the tiles come back when you select a terminal that has one.

## Using the tiles

- **One tile is active,** with a coloured border: the active tab's. It has the keyboard, and the toolbar, macros and SFTP
  apply to it. Click a tile, or its tab, to make it active.
- **Double-click a tile's title** to leave with that terminal showing.
- **Tiles are equal in size.** If they would get too small to use, the area scrolls instead: with the scroll bar, or the
  mouse wheel over a title, as over a terminal the wheel scrolls that terminal.
- **Each terminal is resized** to its tile, as if you had made the window smaller, and back when you leave.
- **An open SFTP panel** is below the tiles, and shows the active terminal's files.

Whether multiview is on isn't saved.

## Typing in all tiles

**Type in all tiles** in the bar sends each key you press to every tile at once: letters, Enter, Tab, the arrows, Ctrl+C
and other Ctrl keys, and text you paste. There is no undo, so look at the bar before you type.

- **While it is on,** the bar and each tile that gets the typing have a warning-coloured frame. The bar says how many
  terminals that is, and those tiles say **typing** next to their title. The active tile's title is in bold.
- **Only the tiles get it,** never a terminal that isn't on show. A terminal that opens while it is on, and gets a tile,
  gets the typing too.
- **Pasted text** reaches each terminal as its program asked for it, so several lines may wait at the prompt in one and
  run at once in another.
- **Serial consoles are left out,** as they are from broadcast, and so is a session that has ended or is reconnecting.
  What you type in a serial console's own tile goes to that one alone.
- **Copying, selecting, scrolling and clearing** stay in the tile you do them in. So do macros.
- **It is off to begin with,** and turns off whenever the tiles stop showing.
- **If the last tile closes while you type,** as when you type `exit` in them all, the rest of what you type goes nowhere.
  Click a terminal to go on.

The broadcast bar is separate, and has its own choice of terminals: it sends a whole line, when you press Enter.

## In the code

`Multiview` (`Views/ViewModels/Multiview.cs`, `MainViewModel.Multiview`) decides which tabs have a tile. It shares its
rule for all terminals or one group with broadcast, in `TabScope`.

`MultiviewHost` puts the tiles (`MultiviewView`) over the tab control's content, as `WebTabPages` does its pages, and
takes that content away while they show. A terminal must never be on show twice, as each `TerminalSurface` sizes the
session to itself. For the same reason the tiles leave the window when they aren't showing, rather than being hidden.

A `TerminalSurface` takes the keyboard when it appears. `MultiviewTile` sets `SurfaceFocus.HeldBack` on every tile but
the active one, so that only that one does.

A `TerminalSurface` raises `TypedEvent` after sending what was typed to its own session. `MultiviewView` sends it on to
`Multiview.OthersFor`, which works out who gets it at that moment by broadcast's rule (`ISessionManager.AcceptsBroadcast`).
`TerminalInput` sends each terminal the arrow keys as the program in it expects them. When the tiles go by themselves,
`Multiview.LiveLost` has `BroadcastBar` hold the keyboard back, as it does when a broadcast loses its group.

`TileGrid` lays the tiles out. `TileScroller` tells it how high the scroll viewer is before it is measured, so that each
terminal is only sized once.
