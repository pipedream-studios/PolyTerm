# Icon sets

An icon set holds icons by stable ID, so changing the set changes every icon at once. Themes use
them ([#442](https://github.com/pipedream-studios/PolyTerm/issues/442)); there is no menu for
picking one. The main toolbar, the connection tree, session tabs and the SFTP browser (its rows, and
its toolbar) draw their icons this way.

**Tab icons are up to the set.** A set shows the protocol's icon on each session tab unless it says
`"tabIcons": false`. `classic` says so: tabs had no icon before icon sets, and the default look
doesn't change.

## Built-in sets

| ID | What it is |
|---|---|
| `classic` | The default: the emoji PolyTerm used before icon sets, as glyphs |
| `lucide` | [Lucide](https://lucide.dev)'s outline icons |

Both are in `src/PolyTerm.App/Assets/IconSets/`, and both have every icon (a test checks this).

**Classic stays the default for a new install**, because it is the look users know. That may be
revisited, but changing it takes a decision. Users pick a [theme](themes.md), which brings its
icons with it: **PolyTerm Outline**, in the themes repository, is PolyTerm's own colours with the
`lucide` icons.

## IDs

| IDs | For |
|---|---|
| `action.<area>.<verb>` | Actions. An action's ID is its icon ID (`Actions/ActionRegistry.cs`) |
| `protocol.<id>` | Protocols, in the connection tree and on tabs (`IProtocolDescriptor.IconId`) |
| `tree.folder`, `tree.adhoc` | The connection tree: folders, and detected COM ports |
| `sftp.folder`, `sftp.file` | The SFTP browser's rows. Its toolbar buttons are actions (`action.sftp.*`) |
| `vault.unlocked`, `vault.locked`, `vault.problem` | The status bar's vault item (see [the status bar](status-bar.md)) |

IDs are a public contract: add to them, but don't rename one that has shipped.

**Adding an action or a protocol** means adding its icon to both built-in sets.

## Format v1

A set is a JSON file. It is data only: path data, text, and PNG and SVG files, with no XAML.

```json
{
  "formatVersion": 1,
  "id": "example",
  "name": "Example",
  "viewBox": 24,
  "style": { "mode": "stroke", "strokeWidth": 2, "lineCap": "round", "lineJoin": "round" },
  "icons": {
    "action.connection.new": { "paths": ["M5 12h14", "M12 5v14"] },
    "action.recording.stop": { "paths": ["M5 5h14v14H5Z"], "style": { "mode": "fill" } },
    "action.connection.quick": { "glyph": "⚡" }
  }
}
```

| Field | Required | Meaning |
|---|---|---|
| `formatVersion` | Yes | `1` |
| `id` | Yes | The set's ID |
| `name` | No | Display name; the ID if left out |
| `viewBox` | No | Width and height of the square the paths are drawn in. Default 24, at most 1024 |
| `style` | No | The set's drawing style; an icon may override any part of it |
| `style.mode` | No | `stroke` (default), `fill` or `glyph` |
| `style.strokeWidth` | No | In view box units. Default 2 |
| `style.lineCap` | No | `round` (default), `square` or `butt` |
| `style.lineJoin` | No | `round` (default), `miter` or `bevel` |
| `tabIcons` | No | `true` (default) or `false`: whether session tabs show the protocol's icon |
| `icons` | Yes | Icons by ID. Each has one of `paths` (SVG path data), `glyph` (text) or `image` (a PNG or SVG file, [below](#images)) |

Colour is never part of a set: an icon takes the foreground colour, unless the theme gives it one of
its own ([`iconColors`](themes.md#icon-colours)). **An image is the exception:** it keeps its own
colours, so the foreground and `iconColors` have no effect on a PNG. An SVG keeps its colours too,
except the parts it draws in `currentColor` ([below](#svg-files)). Unknown fields are ignored.

**Fallback:** an icon missing from the set in use comes from `classic`. An ID that no set has shows
a fallback glyph, which for a protocol is its descriptor's emoji. So a set doesn't have to be
complete. `tabIcons` always goes by the set in use.

### Images

An icon can name a PNG file
([#572](https://github.com/pipedream-studios/PolyTerm/issues/572)) or an SVG file
([#602](https://github.com/pipedream-studios/PolyTerm/issues/602)) instead of paths or a glyph. Only a
theme's own `icons.json` can: the files are in an `icons/` folder beside it, and a built-in set can't
have any.

```json
"icons": {
  "action.connection.new": { "image": "icons/new.png" },
  "protocol.ssh": { "image": { "dark": "icons/ssh-dark.png", "light": "icons/ssh-light.png" } }
}
```

- **One file or two.** A file name is used for Dark and Light alike. An object with both `dark` and
  `light` names one for each, and switching between them swaps the picture while the app runs.
- **Mixed sets.** Paths, glyphs and images can be in one set. An icon has only one of the three.
- **Drawing.** The picture is scaled to the icon's size with good quality, keeping its proportions, and
  faded when disabled, as an icon with its own colour is. Icons are 12 to 30 px across, and twice that or
  more on high-resolution displays, so **64 × 64 px** is a good size for one, and **96 × 96 px** if it is
  to stay sharp at 300%. Use square pictures with a transparent background.
- **Contrast can't be checked** for an image the way it is for `iconColors`. Look at your icons on
  each variant of the theme.
- **File names.** `icons/` and then a plain name of up to 64 letters, digits, hyphens, underscores and
  dots, not starting with a dot and ending `.png` or `.svg`. No other folders, no `..`. Names Windows keeps for
  devices (`CON`, `NUL`, `COM1` and so on) aren't allowed. A theme can't use two names that differ only in
  case, because macOS and Windows treat them as one file. A link, or an `icons` folder that is one, isn't
  followed.
- **Checks.** The file is read up to its limit, and its signature and header are checked before anything
  is decoded, so a small file can't unpack into a huge picture. A file that isn't a PNG, is missing, or is
  over a limit rejects the set, and the theme gets the `classic` icons.
- **Memory.** A PNG's bytes are kept for every installed theme, but are only decoded, on first use, for
  the theme in use. An SVG's bytes are kept the same way and are read, on first use, for the theme in
  use (a normal set takes about a millisecond, and the largest allowed about 60 ms); what is kept
  after that is its small drawing tree.
- **Not yet.** A theme with images can't yet be imported from a zip or installed from the themes
  repository, and the theme checker doesn't accept the folder
  ([#574](https://github.com/pipedream-studios/PolyTerm/issues/574),
  [#575](https://github.com/pipedream-studios/PolyTerm/issues/575)): until then it goes in the themes
  folder by hand.
- **Older versions.** 1.2.0 doesn't read a theme's `icons.json` at all. A version that does but
  predates images refuses a set with an `image`, and the theme gets the `classic` icons there.

### SVG files

An `image` ending `.svg` is read by PolyTerm's own reader and drawn as a vector, so it is sharp at every
size and display scaling
([#573](https://github.com/pipedream-studios/PolyTerm/issues/573)). The full list of what is supported
and what is refused is in the spec comment on that issue, and will move here
([#604](https://github.com/pipedream-studios/PolyTerm/issues/604)).

- **Colours.** An SVG keeps the colours in the file. Parts drawn in `currentColor` take the icon's
  `iconColors` entry, else the text colour, and follow a theme switch. A `color` the file sets itself
  wins over the theme.
- **`iconColors` for an SVG with no `currentColor`** (or one whose `color` the file sets) does nothing,
  so it is ignored, with a warning in the log naming the icon and the file when the theme is first used.
- **Dark and Light** work as for PNG: one file for both, or one for each.
- **Disabled.** An SVG that has colours of its own is faded, as a PNG is. One drawn only in `currentColor`
  follows the foreground, which a disabled button greys.
- **A file the reader refuses** (something unsupported, over a limit, not SVG) rejects the set, with a log
  line naming the file and the element, and the theme gets the `classic` icons, as for a PNG. Because
  only the theme in use is read, that shows when the theme is selected, not when PolyTerm starts.
- **A file that is too costly to draw** (a filter or mask that takes more work than an icon may use)
  shows the icon's fallback glyph, with one log line.
- **Limits.** 128 KiB a file, and the set's files together are held to the same 1 MiB as PNG files.
  There is no pixel limit, because nothing is decoded.

### Limits

The same loader (`Icons/IconSetLoader.cs`) is meant for user-supplied sets later, so it treats
every set as untrusted. A set that is broken or over a limit is **rejected whole**, with a warning
in the log saying why.

| Limit | Value |
|---|---|
| File size | 1 MiB |
| Icons per set | 512 |
| Paths per icon | 16 |
| Characters per path | 4096 |
| Characters per glyph (UTF-16) | 16 |
| Characters in an ID or name | 128 |
| Bytes in one image file | 128 KiB |
| Width and height of a PNG | 256 px |
| All of a set's different image files together | 1 MiB, and 4,194,304 pixels of PNG (16 MiB decoded) |
| Characters in an image's file name | 64 |

## Updating the Lucide set

`lucide.json` is generated by `tools/IconImport`, a dev-time tool that isn't in the solution. It
turns each SVG `path`, `circle`, `ellipse`, `rect`, `line`, `polyline` and `polygon` into path
data, and stops on anything it can't convert faithfully.
`tools/IconImport/lucide-icons.json` says which Lucide version and which icon each ID uses.

1. Get the `icons/` folder and `LICENSE` of that Lucide release.
2. From the repository root:

   ```bash
   dotnet run --project tools/IconImport -- tools/IconImport/lucide-icons.json \
     <path to lucide>/icons src/PolyTerm.App/Assets/IconSets/lucide.json
   ```

3. Copy Lucide's `LICENSE` to `src/PolyTerm.App/Assets/IconSets/Lucide-LICENSE.txt`. It holds both
   notices (ISC, and MIT for the icons that came from Feather), and it ships with the app as
   `licenses/Lucide-LICENSE.txt`.
