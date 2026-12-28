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

## In the code

`Multiview` (`Views/ViewModels/Multiview.cs`, `MainViewModel.Multiview`) decides which tabs have a tile. It shares its
rule for all terminals or one group with broadcast, in `TabScope`.

`MultiviewHost` puts the tiles (`MultiviewView`) over the tab control's content, as `WebTabPages` does its pages, and
takes that content away while they show. A terminal must never be on show twice, as each `TerminalSurface` sizes the
session to itself. For the same reason the tiles leave the window when they aren't showing, rather than being hidden.

A `TerminalSurface` takes the keyboard when it appears. `MultiviewTile` sets `SurfaceFocus.HeldBack` on every tile but
the active one, so that only that one does.

`TileGrid` lays the tiles out. `TileScroller` tells it how high the scroll viewer is before it is measured, so that each
terminal is only sized once.
