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
