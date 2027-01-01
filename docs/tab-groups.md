# Tab groups

Tabs that belong together, such as every production server, can be put in a group with a name and a
colour. Any kind of tab can be in one, and a tab is in one group or none.

A group's tabs sit next to each other, with a line in the group's colour under them and its name in
front of the first one. If the tabs wrap onto another row, the line carries on there. A tab's own colour
still tints its title. Screen readers get the group with the tab's name: "web-1, group prod".

## Using groups

Right-click a **connection folder**:

- **Open All in Tab Group:** opens every available connection directly inside the folder (not subfolders) in a
  group named after the folder. The tabs are placed in the folder's order, even when some connections take longer
  to open. If a group with that name already exists, the tabs join it after any already open there, with its
  existing colour; capitals don't matter. Connections that have their own default group still join the folder's
  group for those tabs, without changing their saved settings. Folders with more than 5 connections ask first.

Right-click a **tab**:

- **Add to Group:** pick a group, or **New Group…** to name one. The tab moves next to the group's other
  tabs. Typing the name of a group that exists already adds the tab to that one; capitals don't matter.
- **Remove from Group:** shown while the tab is in a group.

Right-click the **group's name**:

- **Rename Group…**, which double-clicking the name also does. Giving it another group's name joins the two.
- **Group Colour:** one of the tab colours. A new group starts with one that no other group uses, while
  there is one.
- **Ungroup:** the tabs stay open, and the group goes, unless a saved connection uses it.
- **Close All Tabs:** closes them one by one, each by its connection's **On Close** setting. Cancelling
  one of the questions leaves the rest open.

## Moving tabs and groups

**Drag a tab** along the strip to move it. A line shows where it will go, and nothing moves until you let go.

- **Into a group:** drop it on any of the group's tabs. The line takes the group's colour.
- **Out of a group:** drop it on a tab outside the group, or in the empty space after the last tab.
- **A group's only tab** keeps its group when it moves, unless you drop it in another group.
- **Drag a group's name** to move the whole group. It doesn't go inside another group, but to the nearer end of it.
- **To cancel,** press Escape or let go away from the strip.

**With the keys,** these act on the active tab. They are also in the command palette, and the first two are in the
**Session** menu.

| Command | Key | What it does |
| --- | --- | --- |
| **Move Tab Left**, **Move Tab Right** | Ctrl+Shift+Page Up, Ctrl+Shift+Page Down (⌘ for Ctrl on macOS) | Moves the tab one step. Going into or out of a group is a step of its own, in which the tab stays where it is |
| **Move Tab Group Left**, **Move Tab Group Right** | None | Moves the tab's group past the next tab, or past the whole of the next group |

In a remote desktop, Ctrl+Shift+Page Up and Page Down go to the remote computer, as PolyTerm's other Ctrl shortcuts
do. Use the menu there.

The order isn't saved.

## A connection's default group

In New or Edit Connection, **Organization** has **Tab Group**: none, a group you have, or **New Group…**. The
connection's tabs then open in that group, next to any that are there, however the connection is opened.

- Moving an open tab to another group doesn't change the saved connection.
- Renaming a group, or joining it to another, changes every saved connection that uses it. If one can't be
  saved, the error banner names it. That one keeps the old group, colour included, when PolyTerm next starts.
- A duplicated connection has the same group. Folders don't pass one on to what's in them.

## What happens to a tab's group

| When | The group |
| --- | --- |
| A new tab opens | Its connection's default group, or none, at the end of the strip |
| An ended tab is reconnected | Kept |
| A session is detached, then reattached | Kept. If it was ungrouped meanwhile, it is made again |
| Its last tab closes | Leaves the strip, but stays in **Add to Group** with its colour |
| PolyTerm starts again | Groups that saved connections use are still there, with their colours. The rest are dropped |

## Broadcasting to a group

The broadcast bar (**Broadcast** on the toolbar) sends what you type to the sessions its picker shows: **All
terminals**, or one group. Next to it is how many sessions that reaches now.

- **Where it starts:** the active tab's group, or all terminals if that tab has none.
- **It stays there** when you switch, open or close tabs. Tabs that join or leave the group start or stop
  getting the text straight away.
- **If the group goes,** because its last tab closed, or it was ungrouped or joined to another group,
  broadcast turns off, the box is emptied and the status bar says so. It never moves to other sessions by itself.
- **While you type in the box,** the keyboard stays there when tabs open or close. If broadcast then turns off
  because the group went, the rest of what you type goes nowhere until you click a terminal or tab, or run a
  command. Without a mouse, press Escape, then Tab.
- **Macros** go to the same place while broadcast is on.
- **Left out, in a group too:** serial consoles, remote desktops, web pages, and sessions that have ended or
  are reconnecting. A session that reconnects doesn't get what it missed.

## In the code

`TabGroups` (`Views/ViewModels/TabGroups.cs`, `MainViewModel.Groups`) owns the groups and decides where
grouped tabs go. Add tabs with its `Add`, not `Tabs.Add`, and don't move the active tab with `Tabs.Move`:
the `TabControl` drops its selection. `MoveTab`, `MoveGroup`, `Step` and `StepGroup` move tabs and groups by hand. `MembersChanged` and `Closed` tell of changes once they are complete.

`TabDrag` (`Views/TabDrag.cs`) turns a drag on the strip into one of those moves. It captures the pointer instead of
starting a system drag, so headless tests can run real drags. It moves nothing before the drop, because moving the
active tab builds its terminal control again.

While someone types in the box, `BroadcastBar` sets `SurfaceFocus.HeldBack` on the window, so that a tab closing doesn't
send the rest of a broadcast to one session. A surface that focuses itself when shown must check it, as `WebTabPages`
does for the page of a web tab. On X11, a web page clears its GTK key masks (`X11WebKeyboard`) whenever focus is
outside `WebSurface` or held back, so X11 delivers keys to Avalonia while the mouse rests over the page without
blocking clicks or scrolling on the page. On macOS, `MacWebKeyboard` stops the page taking the keyboard by itself then; on Windows, `Win32WebKeyboard` handles WebView2 focus.

A connection stores its group's name (`tabGroup` in its settings). The names and colours are one list in
`settings.json`, `tabGroups`: `[{"name": "prod", "color": "Red"}]`. A name that isn't in the list still works, and
gets a colour when it is first opened. `SavedTabGroups` (backed by `TabGroupStore`) keeps both in step with `TabGroups`.

`BroadcastTarget` (`Views/ViewModels/BroadcastTarget.cs`) is where broadcasts go. It works out the sessions at the
moment of sending, and `ISessionManager.AcceptsBroadcast` is the one rule for which take input, so the count shown
and what is sent can't differ.
