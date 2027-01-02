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
| `classic` | The default: the emoji PolyTerm used before icon sets, as glyphs, and shapes for the tab status |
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
| `tab.working`, `tab.blocked`, `tab.done`, `tab.error`, `tab.idle` | What the program in a tab is doing (see [tab status](tab-status.md)). Drawn at 12 px; `tab.working` turns about its centre |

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
- **Checks.** The file is read up to its limit, and its signature and header (or SVG structure) are checked before
  anything is decoded, so a small file can't unpack into a huge picture. A file that isn't a valid PNG or SVG, is
  missing, or is over a limit rejects the set, and the theme gets the `classic` icons.
- **Memory.** A PNG's bytes are kept for every installed theme, but are only decoded, on first use, for
  the theme in use. An SVG's bytes are kept the same way and are read, on first use, for the theme in
  use (a normal set takes about a millisecond, and the largest allowed about 60 ms); what is kept
  after that is its small drawing tree.
- **Sharing.** A theme with images can be imported from a zip, installed from the themes repository,
  updated and removed (see [Installed themes](themes.md#installed-themes)). The [theme
  checker](themes.md#checking-a-theme) checks the `icons/` folder too.
- **Older versions.** 1.2.0 doesn't read a theme's `icons.json` at all. A version that does but
  predates images refuses a set with an `image`, and the theme gets the `classic` icons there.

### SVG files

An `image` ending `.svg` is read by PolyTerm's own reader and drawn as a vector, so it is sharp at every
size and display scaling
([#573](https://github.com/pipedream-studios/PolyTerm/issues/573)). It reads a safe part of SVG 1.1 and
of the CSS that icon packs and drawing programs write, and **refuses the rest with a reason** rather than
drawing the icon with parts missing. What is supported, what is refused and the limits are
[below](#what-svg-is-supported).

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
  There is no pixel limit, because nothing is decoded. The rest are [below](#svg-limits).
- **Look at each variant.** Nothing can tell whether a full-colour icon is readable on Dark or on
  Light. Use a file for each, or `currentColor`, where it matters.

#### How `currentColor` and `color` work

| The file | That part is drawn |
|---|---|
| Paints in `currentColor` and sets no `color` | In the icon's `iconColors` entry, else the text colour. A theme switch only needs a redraw |
| Paints in `currentColor` and sets `color` on the element or one above it | In the file's `color`: it wins over the theme |
| Paints in colours or gradients | In those colours |

`iconColors` only reaches the parts in the first row. `currentColor` as a gradient stop or a filter's
flood colour refuses the file. A `var(--x, fallback)` in a paint is read as its fallback, which is how
Figma writes its exports.

**The problem report.** An `iconColors` entry for an icon none of whose parts are in the first row is
ignored, with one warning in the log naming the theme, the icon and the file, the first time the theme is
used. The entry stays in the theme, harmless. The warning is there so the author finds out. Each file of
a Dark and Light pair is judged on its own.

#### What SVG is supported

The reader takes the file as XML and skips its DTD: a `<!DOCTYPE>` does no harm, but **an entity the DTD
declares is not expanded**, and a file that uses one is refused. Nothing is fetched, nothing is run, and no
file outside the theme is read.

| Area | Supported |
|---|---|
| Elements | `svg` (the root only), `g`, `a`, `defs`, `path`, `rect`, `circle`, `ellipse`, `line`, `polyline`, `polygon`; `use` of an element in the same file; `linearGradient`, `radialGradient`, `stop`; `clipPath` of shapes (and a `use` of a shape); `mask`; `filter`; Illustrator's `switch` wrapper |
| Skipped | `title`, `desc`, `metadata`, `script` (never run), and elements and attributes from other namespaces, such as Inkscape's |
| Size | `viewBox`, `width` and `height`; `preserveAspectRatio` at its default, or `none`; lengths in px, unitless, `mm`, `cm`, `in`, `pt` and `pc` |
| Style | Presentation attributes, `style` attributes and `<style>` rules. A rule's selector is a tag, classes and an id, such as `path`, `.a`, `path.a` or `#b`. `fill`, `stroke` and their opacity, width, caps, joins, miter limit and dashes; `fill-rule`, `clip-rule`, `opacity`, `display`, `visibility`, `paint-order`, `shape-rendering` (crisp or not) and `mix-blend-mode` (all 16 modes) |
| Colours | `#rgb`, `#rgba`, `#rrggbb`, `#rrggbbaa`, `rgb()`, `rgba()`, the 148 colour names, `transparent` and `currentColor` |
| Transforms | `matrix`, `translate`, `scale`, `rotate`, `skewX` and `skewY`, written with or without spaces |
| Masks | Luminance, and `mask-type: alpha`; `maskUnits` and `maskContentUnits` of either kind |
| Filters | `feGaussianBlur`, `feOffset`, `feFlood`, `feColorMatrix` (all four types), `feBlend` (all 16 modes), `feComposite` (including `arithmetic`), `feMerge`, `feMorphology`, `feDropShadow`; `in`, `in2`, `result`, primitive subregions, `filterUnits` and `color-interpolation-filters` |

**Refused, with the reason in the log:**

- **Elements:** `pattern`, `image`, `text` and its relatives, `symbol`, `marker`, `foreignObject`,
  animation, a nested `svg`, and any other element not listed above.
- **References:** `use` of a `symbol`, of an `svg` or of anything outside the file, and any URL that
  isn't `#id`.
- **CSS:** `@import` and the other at-rules, text in a `<style>` outside a rule, and selectors with
  combinators (`g path`), attributes or pseudo-classes (`:hover`).
- **Units and modes:** `clipPathUnits="objectBoundingBox"`, a `clipPath` with a `clip-path` of its own,
  `primitiveUnits="objectBoundingBox"`, a `filter` with an `href`, and `preserveAspectRatio` that isn't
  the default or `none`.
- **Filters:** `feTurbulence`, `feImage`, `feDisplacementMap`, `feComponentTransfer`, `feTile`, the
  lighting filters, the `BackgroundImage`, `BackgroundAlpha`, `FillPaint` and `StrokePaint` inputs, and
  filter functions such as `blur()`.
- **Values:** `em` and `%` lengths (a gradient's own coordinates may be percentages), marker
  properties, a gradient with `fr`, and any number, colour or transform the reader can't read. It never
  guesses a value.
- **The file:** one that isn't XML, whose root isn't `svg`, or that has no `viewBox` and no `width` and
  `height`.

Of the 63,986 files in 22 public icon packs, the spike behind this
([#571](https://github.com/pipedream-studios/PolyTerm/issues/571)) refused 57 (0.09%) and drew the rest
within 2% of the pixels of resvg's drawing of them.

#### SVG limits

Every limit is checked while the file is read, so a hostile file is refused in milliseconds. An element that
a `use` brings in again counts each time.

| Limit | Value |
|---|---|
| File size | 128 KiB |
| Elements drawn | 2,000 (8,000 of any kind in the XML) |
| Nesting | 16 deep, a `use` counting as a level (64 in the XML) |
| `use` inside `use` | 8 |
| Characters of path data (or `points`) in one shape | 64,000 |
| Path operations drawn, all together | 250,000 |
| A `style` attribute; the rules in `<style>` | 4,096 characters; 1,024 rules |
| Gradients that name another gradient | 8 in a row |
| Elements with a mask; with a filter | 128 each |
| Primitives in one filter | 24 |
| A filter's graph, where a result two primitives use counts twice | 128 |
| Filtered elements inside filtered elements | 4 |
| `feMerge` inputs | 16 |
| Blur (`stdDeviation`) | 256 units, and no more than the drawing's size |
| `feMorphology` radius | 4 |
| Any number | 1,000,000,000 |

**The draw is limited too.** Masks, filters, blend modes and group opacity each need a layer, and a file
within the limits above could still ask for seconds of work. So the drawing keeps count, and an icon that
needs more than 400 times its area in pixels (and at most 64 million) isn't drawn at all: its fallback glyph
is shown instead, with one log line. The most a real file used in the spike was 150 times. If the app isn't
drawing with Skia, an SVG can't be drawn, and the log says so once.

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
