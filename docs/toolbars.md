# Toolbar layouts

The main toolbar is built from a list of items saved in `settings.json`
([#453](https://github.com/pipedream-studios/PolyTerm/issues/453), part of
[#442](https://github.com/pipedream-studios/PolyTerm/issues/442)). A toolbar with no saved list shows
its built-in layout, which looks and works as the toolbar always has. The SFTP browser's toolbar works
the same way, see [SFTP toolbar](#sftp-toolbar).

```json
{
  "toolbars": {
    "main": ["action.connection.new", "action.recording.toggle", "separator",
             "action.broadcast.toggle", "spacer", "action.app.exit"]
  }
}
```

A toolbar can also say how it looks
([#454](https://github.com/pipedream-studios/PolyTerm/issues/454)). Its entry is then an object, and every
key in it is optional:

```json
{
  "toolbars": {
    "main": { "items": ["action.connection.new", "spacer", "action.app.exit"],
              "showLabels": false, "iconSize": "large" }
  }
}
```

| Key | Meaning | Default |
|---|---|---|
| `items` | The list above. Left out, the built-in layout applies, and later builds' new actions join it. | built-in layout |
| `showLabels` | `false` hides the short text under each icon. A button keeps it as its accessible name, and the tooltip still shows. | `true` |
| `iconSize` | `"small"` (16), `"normal"` (22) or `"large"` (30). Small also takes less room round each button, so the bar is smaller. | `"normal"` |
| `spacing` | `"compact"`, `"normal"` or `"roomy"`: how much room there is round and between the buttons ([#478](https://github.com/pipedream-studios/PolyTerm/issues/478)). It adds to the room that comes with the icon size, so `"normal"` is the room each icon size has always had, and small icons stay tighter than large ones. The numbers are in `ToolbarMetrics`. | `"normal"` |

A plain list is the same as an object with only `items`, and that is how the file is written when nothing
else is set. A value that isn't one of these counts as the default, and keys this build doesn't know are
written back as they were.

## Customise toolbar

**View → Customise Toolbar…**, or right-click the toolbar and choose **Customise toolbar…**
([#473](https://github.com/pipedream-studios/PolyTerm/issues/473)), edits the main toolbar on the toolbar itself.
The SFTP browser's toolbar is edited the same way, from its own right-click menu or **View → Customise SFTP
Toolbar…** ([#475](https://github.com/pipedream-studios/PolyTerm/issues/475), see [SFTP toolbar](#sftp-toolbar)).

- **On the toolbar:** the buttons turn into tiles with the same icon and label, the size the buttons are. They
  can't run anything while you edit. A dashed outline goes round each group (what is before the spacer, and what
  is after it), and the spacer is the gap between the two outlines.
- **In the small "Edit Toolbar" window:** under **Actions**, a tile for each action that isn't on the toolbar
  (settings that make little sense as a button are left out, as [listed below](#what-isnt-offered)), plus
  parameterised actions such as **Connect…** and **Run Macro…** ([#530](https://github.com/pipedream-studios/PolyTerm/issues/530)),
  which stay in the window so you can add more than one saved connection or macro. Dropping one onto the toolbar
  (or pressing **Enter** / **Space** on it) opens a filterable picker to choose which connection or macro the button
  runs; cancelling adds nothing. Under **Layout**, the tiles that arrange the buttons rather than run anything: a
  separator, and the spacer (faded while the toolbar has one, since a toolbar has one).
- **Add** by dragging a tile from the window onto the toolbar: a blue line shows where it will go.
  **Move** by dragging a tile along the toolbar. **Remove** by dragging a tile of the toolbar back onto the window.
- **Show labels**, **Icon size** (small, normal or large) and **Spacing** (compact, normal or roomy) are in the
  window, and the tiles on the toolbar follow them as you change them.
- **Reset to default** shows the built-in layout and look.
- **Done** saves, and the toolbar follows at once. **Cancel**, or closing the window, leaves everything as it was.
  Nothing is saved before Done. An item this build doesn't know (from a newer build) stays, and an action is on
  the toolbar once.

A toolbar wider than the window scrolls while it is edited.

### With the keys

Everything the drags do can be done with the keys
([#477](https://github.com/pipedream-studios/PolyTerm/issues/477)). The window opens with the keys on its first
tile.

| Where | Key | What it does |
|---|---|---|
| The window | Left, Right (or Up, Down), Home, End | Go between the tiles of a group. Tab goes from **Actions** to **Layout**, then to Show labels, Icon size, Spacing and the buttons. |
| The window | Enter or Space | Puts the tile on the toolbar after the chosen button, or at the end if none is chosen. The added button becomes the chosen one, so adding again goes after it. |
| The toolbar | Left, Right (or Up, Down), Home, End | Go between the buttons. The one the keys are on is the chosen one. |
| The toolbar | Alt (⌥ on macOS) with Left or Right (or Up or Down) | Moves the chosen button along the toolbar. |
| The toolbar | Delete or Backspace | Takes the chosen button off. The keys go to the one that takes its place, or to the window once the toolbar is empty. |
| Either | F6 | Goes to the other: from the window to the chosen button (or the first), and back to the tile you left. |
| The toolbar | Escape | Goes back to the window, like F6. Nothing is lost. |
| The window | Escape | Cancel: puts the toolbar back as it was and closes the window. |

- **The chosen button has a ring round it.** While the keys are in the window, a blue line after it shows where
  Enter adds. A click doesn't choose a button, so the ring and the line only show once the keys are used.
- **Screen readers** read each tile as an item of a list, with its name, its description and its place ("3 of 9").
  A line in the window says what the last key did ("Moved Macros to 3 of 9."), and is read out as it changes.

If the result is the built-in layout, Done saves no list of items, so the toolbar keeps following the built-in
one. If it is the built-in layout with the default look, it saves nothing at all. **Reset to default** in the
toolbar's right-click menu does that without opening the editor.

One toolbar is edited at a time: **Customise toolbar…** does nothing while another edit is open, and the right-click
menu of a toolbar being edited is off until Done or Cancel.

The Customise dialog with two lists that came before
([#454](https://github.com/pipedream-studios/PolyTerm/issues/454)) is gone. It was replaced for the main toolbar in
[#473](https://github.com/pipedream-studios/PolyTerm/issues/473) and for the SFTP toolbar in
[#475](https://github.com/pipedream-studios/PolyTerm/issues/475).

### What isn't offered

The window offers the actions that aren't on the toolbar, including ones an update added. Settings and menu-only
items that make little sense as a button are left out (`UiAction.OfferedOnToolbar` = false): the MCP approval
policies and rate limit, which have no on state and are too easy to click by accident, the Dark, Light and System
theme choices, Close Tab (every tab has its own close button), the single Record button that turns into Pause and
Resume (`action.recording.toggle`; the built-in Record, Pause and Resume already take each other's place), and the
dialog/settings entries added for the menu bar (such as Detached Sessions, Command Palette, Terminal Appearance,
Customise Toolbar, Copy on Select, Keep Ended Sessions Open, Ask Before Quitting, Start PolyTerm
for Agents, Vault Provider, Vault Login, Open Log Folder, Check for Updates, Check for Updates Automatically,
Remove the Copy for Everyone and About), plus the tab and tab-group move actions. They stay available
by ID in `settings.json`, and the ones with a `PaletteTitle` stay in the command palette.

## Items

| Item | Meaning |
|---|---|
| An action ID, such as `action.connection.new` | A button for that action. IDs are a public contract: once shipped, one isn't renamed. The list is in `ActionRegistry`. |
| `{"action": "<id>", "param": "<value>", "label": "<fallback>"}` | A button for a parameterised action ([#530](https://github.com/pipedream-studios/PolyTerm/issues/530)), such as `action.connection.connect` (saved connection GUID) or `action.macros.run` (macro GUID). `label` is optional and shown if the target is later deleted. Unknown keys on the object are kept when saved. |
| `separator` | A vertical line. |
| `spacer` | Everything after it is right-aligned. |

## Rules

- **No entry means the built-in layout** (`ToolbarLayout.DefaultMain`). An empty list is a layout of its
  own: a toolbar with nothing on it.
- **Unknown IDs** (say, from a newer build) aren't drawn, but they stay in the file: nothing rewrites
  the saved list except a change made to it.
- **A parameterised button whose target no longer exists** (a deleted connection or macro) is shown disabled
  with its cached label (or a generic fallback) and a tooltip explaining it is unavailable, rather than dropped
  silently. It can be removed in Customise toolbar.
- **An action named twice** is drawn at its first place only (for parameterised actions, deduplication is by
  `(action, param)` pair, so multiple connections or macros can sit on the same bar). A second `spacer` is ignored.
- **Command palette:** parameterised actions expand their available choices into the command palette
  (`Connect` for saved connections, `Macros` for saved macros when a terminal session is open).
- **A separator hides itself** while nothing visible is on one side of it in its group (the groups are
  the two sides of the `spacer`), and when another separator already shows in between. The recording
  buttons come and go with the active tab, so the lines around them follow.
- **New actions** that an update adds don't appear in a saved layout. The built-in layout gets them. Customise
  toolbar ([#454](https://github.com/pipedream-studios/PolyTerm/issues/454)) offers them as available.
- **A value that isn't a valid list of items** (strings or item objects with a string `action`) counts as no
  entry, so a typo costs the layout and not the rest of the settings. Toolbars this build doesn't know are written
  back as they were. Note that builds from before [#530](https://github.com/pipedream-studios/PolyTerm/issues/530)
  only accept lists of strings, so they treat a layout containing an item object as unsaved (showing the built-in
  toolbar, and overwriting the saved layout if edited in that older build).
- **Changes apply while the app runs.** `ToolbarLayoutStore.Set` and `Reset` save the settings and raise
  `Changed`, and the main window rebuilds. Editing `settings.json` by hand is read at the next start.

## Menu bar

The main window's menu bar is built from the same action registry (`ActionRegistry`) as the toolbars and command
palette ([#529](https://github.com/pipedream-studios/PolyTerm/issues/529)).

- **Structure:** `MenuBarLayout.Default` defines the menus (`File`, `Session`, `Macros`, `MCP`, `View`, `Help`)
  declaratively using the same stable `action.<area>.<verb>` IDs. `MenuBarBuilder` turns that definition into
  Avalonia `MenuItem`s bound to each `UiAction`'s `Command`, `IsEnabled`, `IsVisible`, `MenuText`, `ToolTip`
  (or `DisabledToolTip` when only shown while disabled), `Gesture` and (for checkable items such as
  **View → Copy on Select**) `IsChecked`.
- **Text and shortcuts:** `UiAction.MenuHeader` carries the menu wording with its `_` keyboard access key (falling
  back to `PaletteTitle`, then `Label`), while a menu entry may override it when a placement needs shorter or
  context-specific wording (such as **File → New Connection → Local Shell** or **View → SFTP Sidebar**). Keyboard
  shortcuts (`UiAction.Shortcut` / `UiAction.Gesture`) drive the menu item's `InputGesture`, the command palette's
  hint, and the window's shortcut handling from one place.
- **Visibility vs enabled state:** menu items follow `UiAction.IsVisible` by default (hiding **Pause Recording**,
  **Resume Recording**, the active vault's **Login…** item, **Check for Updates Automatically** and
  **Remove the Copy for Everyone…** when they don't apply). **Start Recording…** and **Stop Recording**
  stay visible in the **Session** menu (`AlwaysVisible`) and grey out when inapplicable, rather than swapping in
  place as they do on the toolbar.
- **Menu-only submenus:** **View → Theme** (`ThemeMenu`, populated dynamically from built-in and installed themes)
  and **File → New Connection → &lt;protocol&gt;** (which passes a protocol ID directly) remain menu-only
  slots/entries inside `MenuBarLayout.Default`.
- **macOS:** `NativeMenuMirror` still hides the in-window menu bar and mirrors it into the global macOS menu bar
  after `MenuBarBuilder` populates it, excluding `action.app.exit` and `action.help.about` (which live in the macOS
  app menu) and mapping `Ctrl` shortcuts to `⌘`.
- **Customisation:** menus are not yet customisable in `settings.json`; `MenuBarLayout.Default` is built in.

## SFTP toolbar

The toolbar over the SFTP browser's file list is the `sftp` toolbar
([#457](https://github.com/pipedream-studios/PolyTerm/issues/457)). It follows every rule above, with its
own entry in `settings.json` and its own actions:

| Action | What it does |
|---|---|
| `action.sftp.up` | Goes to the parent directory |
| `action.sftp.refresh` | Lists the directory again |
| `action.sftp.newFolder` | Asks for a name and creates a folder |
| `action.sftp.edit` | Opens the selected file in a local editor, and uploads it again on save |
| `action.sftp.rename`, `action.sftp.permissions`, `action.sftp.delete` | Act on the selected entry |
| `action.sftp.download`, `action.sftp.upload` | Download the selected file; upload files into this directory |

```json
{
  "toolbars": {
    "sftp": { "items": ["action.sftp.up", "action.sftp.refresh", "spacer", "action.sftp.download", "action.sftp.upload"],
              "iconSize": "large" }
  }
}
```

- **Built-in layout** (`ToolbarLayout.DefaultSftp`): Up, Refresh, the path box, then Edit, Rename, Permissions,
  Delete, + Folder, Download and Upload. It looks as it always has: Up and Refresh show an icon, Download and
  Upload an icon and text, and the rest text.
- **The path box is this toolbar's `spacer`** ([#475](https://github.com/pipedream-studios/PolyTerm/issues/475)):
  buttons before it sit to its left, and buttons after it to its right, and it takes the room between them. With
  no spacer there is no path box, and every button is on the left. The item is still saved as `spacer`, so
  layouts saved before keep working.
- **Show labels** off gives every button its icon alone. Icons are 13, 16 or 22 points (small, normal, large),
  and 16 is how they have always been drawn.
- **Spacing** changes only the room at the sides of each button, between the buttons and either side of a
  separator. The buttons stay 28 points tall, the height of the path box.
- **The actions** act on the active tab's SFTP browser, so they are off while its panel is closed or the tab has
  none. The command palette lists them (as "SFTP: …") only while the panel is open. The main toolbar's Customise doesn't offer them, and this
  toolbar's Customise offers only these.
- **Customise** with a right-click on the toolbar: **Customise toolbar…** and **Reset to default**. They
  change every SFTP panel at once. **View → Customise SFTP Toolbar…** does the same as Customise toolbar… for
  the active tab's panel, and is off while that tab has no SFTP panel open
  ([#477](https://github.com/pipedream-studios/PolyTerm/issues/477)).
- **Editing by dragging** ([#475](https://github.com/pipedream-studios/PolyTerm/issues/475)) works as
  [above](#customise-toolbar), on the panel you right-clicked, in an "Edit SFTP Toolbar" window. The tiles are
  laid out as the bar is: they look like its buttons (the icon beside the label, and each action's own mix of icon
  and text), and the path box is a tile that fills the room between the two groups. The window offers a
  **Path box** tile where the main toolbar's has a Spacer: drag the path box off the toolbar to take it away, and
  drag it back from the window to put it in. Its tile in the window fades while the toolbar has one. Other panels
  keep their buttons, and follow on Done.
