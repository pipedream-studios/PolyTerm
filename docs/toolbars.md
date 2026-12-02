# Toolbar layouts

The main toolbar is built from a list of items saved in `settings.json`
([#453](https://github.com/pipedream-studios/PolyTerm/issues/453), part of
[#442](https://github.com/pipedream-studios/PolyTerm/issues/442)). A toolbar with no saved list shows
its built-in layout, which looks and works as the toolbar always has.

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
| `iconSize` | `"small"` (16), `"normal"` (22) or `"large"` (30). | `"normal"` |

A plain list is the same as an object with only `items`, and that is how the file is written when nothing
else is set. A value that isn't one of these counts as the default, and keys this build doesn't know are
written back as they were.

## Customise toolbar

**View → Customise Toolbar…**, or right-click the toolbar, opens a dialog with:

- **Available**: the actions that aren't on the toolbar, including ones an update added. Settings that make
  little sense as a button are left out (`UiAction.OfferedOnToolbar` = false): the MCP approval policies and
  rate limit, which have no on state and are too easy to click by accident, and the Dark, Light and System
  theme choices, Close Tab (every tab has its own close button), and the single Record button that turns into
  Pause and Resume (`action.recording.toggle`; the built-in Record, Pause and Resume already take each other's place). They stay in the command palette, and a layout in `settings.json` that names one still shows it.
- **On the toolbar, left to right**: the items, with **Move up** and **Move down**, **Add separator** and
  **Add spacer** (a toolbar has one). An item this build doesn't know (from a newer build) is listed under its
  ID and stays until you remove it.
- **Show labels** and **Icon size**.
- **Reset to default**, which shows the built-in layout and look in the dialog. Nothing is saved until **OK**,
  and **Cancel** leaves everything as it was.

The keyboard works throughout: Tab between the lists and buttons, Alt+Right adds the selected action,
Delete or Alt+Left removes the selected item, Alt+Up and Alt+Down move it.

OK saves the layout and the toolbar changes at once. If the result is the built-in layout, it saves no list
of items, so the toolbar keeps following the built-in one. If it is the built-in layout with the default look,
it saves nothing at all. **Reset to default** in the toolbar's right-click menu does that without the dialog.

## Items

| Item | Meaning |
|---|---|
| An action ID, such as `action.connection.new` | A button for that action. IDs are a public contract: once shipped, one isn't renamed. The list is in `ActionRegistry`. |
| `separator` | A vertical line. |
| `spacer` | Everything after it is right-aligned. |

## Rules

- **No entry means the built-in layout** (`ToolbarLayout.DefaultMain`). An empty list is a layout of its
  own: a toolbar with nothing on it.
- **Unknown IDs** (say, from a newer build) aren't drawn, but they stay in the file: nothing rewrites
  the saved list except a change made to it.
- **An action named twice** is drawn at its first place only. A second `spacer` is ignored.
- **A separator hides itself** while nothing visible is on one side of it in its group (the groups are
  the two sides of the `spacer`), and when another separator already shows in between. The recording
  buttons come and go with the active tab, so the lines around them follow.
- **New actions** that an update adds don't appear in a saved layout. The built-in layout gets them. The
  Customise toolbar dialog ([#454](https://github.com/pipedream-studios/PolyTerm/issues/454)) lists them
  as available.
- **A value that isn't a list of strings** counts as no entry, so a typo costs the layout and not the
  rest of the settings. Toolbars this build doesn't know are written back as they were.
- **Changes apply while the app runs.** `ToolbarLayoutStore.Set` and `Reset` save the settings and raise
  `Changed`, and the main window rebuilds. Editing `settings.json` by hand is read at the next start.
