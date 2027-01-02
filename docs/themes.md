# Themes

A theme sets the colours and the icons together
([#442](https://github.com/pipedream-studios/PolyTerm/issues/442)). The user picks one in
View → Theme, or in the command palette ("Theme: …"). Switching applies while the app runs, and the
choice is saved. Colours of one theme can't be mixed with the icons of another.

Terminals have their own colour schemes (View → Terminal Appearance, and [below](#terminal-schemes)),
which themes don't change.
The macOS menu bar and the window title bars stay native. Fluent's own controls (menus, drop-downs,
tooltips, buttons, text boxes, tabs and the rest) take the theme's accent, and their surfaces follow
the window, panel, toolbar and divider colours it sets ([how](#fluents-own-controls)). Text stays
Fluent's: white on Dark, black on Light.

## The built-in theme

| ID | Name | Variants | Icons |
|---|---|---|---|
| `polyterm` | PolyTerm (the default) | Dark and Light | `classic` |

**The default theme keeps the look users know.** Changing it takes a decision.

**It is the only built-in theme** ([#526](https://github.com/pipedream-studios/PolyTerm/issues/526)).
Every other theme is in [PolyTerm-Themes](https://github.com/pipedream-studios/PolyTerm-Themes) and is
installed from the Browse tab (below). PolyTerm Outline, Nord and Solarized Light were built in until
then, and kept their IDs when they moved. Someone who had chosen one of them sees the default theme until
they install it, and then gets it back, because the saved choice isn't changed.

## Installed themes

PolyTerm also loads themes from `themes/<id>/` in its data folder, when it starts. They are listed under
the built-in ones, by name, and go through the same loader and checks.

| System | Folder |
|---|---|
| Windows | `%AppData%\PolyTerm\themes` |
| macOS | `~/Library/Application Support/PolyTerm/themes` |
| Linux | `~/.config/PolyTerm/themes` |

**View → Theme → Manage Themes…** (also in the command palette) lists every theme, switches between
them, installs one from the themes repository or a zip file, and removes installed ones. Nothing needs a
restart. It does the same for terminal schemes ([below](#managing-schemes)).

**The Browse tab** lists the themes in
[PolyTerm-Themes](https://github.com/pipedream-studios/PolyTerm-Themes), with a strip of each variant's
main colours: window, toolbar, dividers, accent and secondary text.

- **Icons and font.** Under each strip is a small box in the variant's window colour and text colour, so
  Dark and Light each look as they will. It shows four icons from the theme's icon set (a folder, an SSH
  session, a Remote Desktop session and a settings icon), drawn as the set draws them: emoji or text
  symbols, outline, filled, or the theme's own PNG or SVG files. An icon the set doesn't have is the
  default set's, as it is in use. An icon with a colour of its own in the variant has that colour.
  Below the icons is the theme's name in the theme's font and size, if it sets either. A font that isn't
  installed on this computer isn't drawn in some other font: the box says "*font* isn't installed here"
  instead. A theme that sets no font has no sample line. Hovering over the box, or a screen reader, gives
  the same in words, such as "Icons: outline. Font: Inter 13".
- The Installed tab has the same boxes.
- **What it costs.** The list only draws the rows that are on screen, and a row reads only its four icons:
  an SVG file is read, and a PNG decoded, for those and no others, and not when the theme is listed.
  The pictures decoded for Browse are released when the window closes.

- **Licence** opens the theme's licence text, which can be read before the theme is installed. It is only
  there for a theme with a [`LICENSE.txt`](#the-licence-file). The Installed tab has the same button for
  installed themes. The text is plain: it can be selected and copied, and nothing in it is a link.

- **What it downloads (issue #628).** Opening the tab downloads one small file from GitHub, the
  [index](#the-themes-repositorys-index) of the newest release of the themes repository, and the list, with its
  colour strips and fonts, is drawn from it. PolyTerm doesn't contact GitHub for themes at any other time. A
  theme's own files come one zip at a time, from the same release, and only when they are needed: when the
  theme is installed or updated, when its **Licence** is opened, and, for a theme with icons of its own, when its
  row is first drawn, so that its icons can be shown (until they arrive it shows the default ones; nothing is
  said if that fails). At most three zips download at once, and each is kept in memory until the window closes.
  A zip that isn't the size and SHA-256 the index gives for it is refused. Each download fails if no data arrives
  for 30 seconds or if it takes longer than 5 minutes in all, so a slow connection can still finish a large one.
  An index for a newer version of PolyTerm is refused with a message to update.
- **Install** doesn't switch to the theme. The button then becomes **Use**.
- **Update…** is offered when the installed theme's files differ from the index's, images included, and
  asks before replacing them. Files are compared by size and SHA-256, not versions (`LICENSE.txt` too), so it is also offered
  for a theme you have changed yourself, and nothing is downloaded to find out. Nothing updates by itself.
- A theme this version can't use isn't listed. The tab says how many there are, and the log says why.

**Import from Zip…** takes a zip of up to 16 MiB with one theme in it. `theme.json` is at the top of the
zip or in a folder there, with any `icons.json` and `LICENSE.txt` beside it. Only those three files, and the
image files in `icons/` that `icons.json` names, are read: a screenshot or any other file in the zip is ignored, and
nothing is extracted by the names in the zip. The window says why a theme was refused, or what in it was
dropped or ignored, which is a way to check a theme while writing it: an image that is missing, too big or
not a valid PNG or SVG is named, with the reason, and the theme gets the `classic` icons. A `LICENSE.txt` that can't be
shown is named in the same way, and the theme is imported without it. A theme with the same ID is
only replaced after asking, and importing doesn't switch to the theme, unless it replaces the one in use.

**Installing over a theme** writes every file beside its place first, and only then puts them in place, so
that a disk that fills up or a file that is locked leaves the old theme as it was. Images the old version
had and the new one doesn't are deleted, and the `icons/` folder with them if nothing else is in it. A
`LICENSE.txt` the new version doesn't have is deleted too, because it belonged to the old one. Other files
you put in the theme's folder are left alone.

**Removing** deletes the theme's `theme.json`, `icons.json` and `LICENSE.txt`, the images `icons.json` names, the
`icons/` folder if nothing else is in it, and the theme's folder if nothing else is in it. If the theme is
in use, PolyTerm goes back to the default one. A theme folder that is a link only loses the link, and
nothing is deleted through a link in `icons/`. If `icons.json` can't be read, the images it would have
named stay, because PolyTerm doesn't know which are the theme's.

A folder put there by hand works too, and is picked up at the next start.

**An installed theme's ID** names its folder, so it has stricter rules, and a theme that breaks one is
left out with a warning in the log:

- 1 to 64 characters, only `a-z`, `0-9` and `-`.
- The same as the folder's name.
- Not a built-in theme's ID, and not a name Windows keeps for itself (such as `con` or `com1`).

## Dark, Light and System Default

This is a separate choice, under the themes in View → Theme. A theme with both variants shows the
one chosen, and **System Default** (what a new install gets) follows the system setting. A theme with
one variant shows that one: the choice is greyed out, and kept for other themes.

In `settings.json`, `theme` holds the theme's ID and `themeVariant` holds `Dark`, `Light` or
`Default`. An ID that no theme has falls back to `polyterm`; the saved value stays until the user
picks a theme.

## Format v1

A theme is a folder: `theme.json`, optionally a [`LICENSE.txt`](#the-licence-file), and optionally the theme's
own `icons.json`, with PNG or SVG files for its icons in an `icons/` folder beside it
([images](icon-sets.md#images)). The built-in ones are
in `src/PolyTerm.App/Assets/Themes/`. A theme is data only. No XAML is ever loaded.

```json
{
  "formatVersion": 1,
  "id": "example",
  "name": "Example",
  "icons": "lucide",
  "fonts": { "ui": { "family": "Fira Sans", "size": 13 } },
  "variants": {
    "dark": {
      "colors": { "Fluent.Accent": "#5E81AC", "PolyTerm.Recording.Active": "#D9848C" },
      "iconColors": { "action.connection.quick": "#E5A50A", "protocol.ssh": "#4CAF50" },
      "suggestedTerminalScheme": "Nord"
    }
  }
}
```

| Field | Required | Meaning |
|---|---|---|
| `formatVersion` | Yes | `1` |
| `id` | Yes | The theme's ID, which the settings store |
| `name` | No | Display name; the ID if left out |
| `author` | No | Who made the theme |
| `license` | No | The theme's licence as an [SPDX](https://spdx.org/licenses/) expression, such as `MIT` or `MIT AND ISC`. It is shown in the theme's details line. The text is the [`LICENSE.txt`](#the-licence-file) |
| `description` | No | A sentence or two about the theme |
| `icons` | No | A built-in icon set's ID, or `"./icons.json"` for the theme's own ([format](icon-sets.md)). `classic` if left out |
| `fonts.ui` | No | The UI's font, for both variants ([below](#fonts)) |
| `…family` | No | An installed font family's name. Inter if left out |
| `…size` | No | The size of normal text, from 11 to 16. 14 if left out |
| `variants` | Yes | `dark`, `light` or both |
| `…colors` | No | Colours by name, laid over the base's own |
| `…iconColors` | No | A colour for single icons, by [icon ID](icon-sets.md#ids) |
| `…suggestedTerminalScheme` | No | The name of a terminal scheme that suits the variant, built in or [installed](#terminal-schemes). New terminals use it when no scheme is chosen (View → Terminal Appearance set to Match theme, and none on the connection). A name that isn't a scheme is kept, and terminals use the default scheme until one of that name is installed. Manage Themes says so. Only a name that isn't a short string is ignored, with a log line |

Colours are written `#RRGGBB` or `#AARRGGBB`. Unknown sections are ignored with a log line, so that
later additions don't break older versions. Versions before `fonts` ignore it in the same way.

### Fonts

A theme can set the UI's font and its size
([#528](https://github.com/pipedream-studios/PolyTerm/issues/528)): menus, dialogs and the connection
tree. It can't change:

- **Terminals**, which have their own font (View → Terminal Appearance).
- **Icons**, which keep their own fonts: Inter, then the colour emoji font, then the system's default.
- **Fixed-width text** in dialogs, such as the SFTP and Macros windows and host keys.
- **Text with a size of its own**, such as toolbar labels, headings and secondary text: `size` is the size
  of normal text. Such text still takes the theme's font.
- **Toolbar spacing**, which is chosen per toolbar ([#478](https://github.com/pipedream-studios/PolyTerm/issues/478)).

**Only installed fonts.** A theme names a font and doesn't carry one. A font that isn't installed on the
machine is replaced by Inter, with a line in the log, so a theme that names one should say so in its
description. The theme's font is followed by the colour emoji font and the system's default, so that
emoji stay in colour.

**The user's choice wins.** View → Theme → **Interface Font…** (also in the command palette) sets a font
and a size of the user's own. Each is "Match theme" until chosen, and the theme's font, or Inter, is used
for the rest. In `settings.json` they are `interfaceFontFamily` and `interfaceFontSize`; a size outside 11
to 16 is ignored.

The loader drops, with a log line, a `family` that isn't one font's name of up to 128 characters
(a `,`, `#`, `:`, `/` or `\` isn't allowed, since they could name a list of fonts or a file), and a `size`
that isn't a number from 11 to 16. While the font is Inter at 14 the app leaves Fluent's own font alone,
so the default look doesn't change.

### Colour names

- **PolyTerm's tokens:** every `PolyTerm.…` name in `src/PolyTerm.App/Themes/Tokens.axaml`.
- **These Fluent colours:**

| Name | What it colours |
|---|---|
| `Fluent.Accent` | Checkboxes, the selected tab's line, selections and other highlights. Fluent's darker and lighter shades are derived from it |
| `Fluent.WindowBackground` | Windows and dialogs |
| `Fluent.PanelBackground` | Panels such as the SFTP browser, including lists, and the fill of text boxes |
| `Fluent.ChromeBackground` | The toolbar, and Fluent's menus, drop-downs and tooltips |
| `Fluent.Divider` | Divider lines |
| `Fluent.TextMuted` | Secondary text |

The normal text colour can't be set: it comes from the variant's base, white on Dark and black on
Light. Anything a variant leaves out keeps the base's colour.

### Fluent's own controls

Each Fluent control draws its colours from a small base palette. A theme that sets a window, panel,
toolbar or divider colour gives Fluent a palette made from them (`Themes/FluentPalette.cs`), so
controls that no theme names, such as a drop-down's list or a tooltip, follow without a name of
their own. Anything the palette doesn't cover stays Fluent's.

Fluent works its colours out the first time they're asked for and doesn't redo that when the palette
changes. So each theme with colours of its own gets its own copy of Fluent, with the palette set
before it is used, and `ThemeManager` swaps the copy in on a switch. The themes that leave those
colours alone, the default among them, use the original, so their look doesn't change. A new theme
needs nothing for this. A new Fluent colour only needs a name if it's worth setting on its own.

### Icon colours

An icon with an entry in `iconColors` is drawn in that colour wherever its ID appears. Without one it
takes the text colour. Colour emoji keep their own colours. For Record and Resume, an entry wins over
the `PolyTerm.Recording.Active` token. While disabled, an icon with its own colour is faded. A PNG
ignores the entry; an SVG takes it for the parts drawn in `currentColor`, and an entry for an SVG that has
none is ignored, with a warning when the theme is first used ([SVG files](icon-sets.md#svg-files)).

### Icon files

A theme's own icons can be PNG or SVG files ([#573](https://github.com/pipedream-studios/PolyTerm/issues/573)).

- **Where they go.** In an `icons/` folder beside `theme.json` and `icons.json`, named by the `image` field
  of the icons that use them (`"image": "icons/ssh.svg"`). One file serves both variants, or give a
  `dark` and a `light` file. The [rules for names, sizes and limits](icon-sets.md#images) are in the icon
  set format.
- **Drawing SVG.** An SVG keeps its own colours. Draw the parts that should follow the theme in
  `currentColor`, and they take the text colour, or the icon's `iconColors` entry. The file can set a
  `color` of its own, which then wins. What the reader supports and refuses is
  [listed with the icon sets](icon-sets.md#what-svg-is-supported): a file with anything unsupported
  rejects the set, and the theme gets the `classic` icons.
- **Look at your icons on each variant.** Nothing checks that a full-colour icon is readable on Dark and on
  Light, as the contrast checks do for `iconColors`. Open the theme on both variants, at the sizes you
  care about, before sharing it.
- **Sharing.** A theme with an `icons/` folder can be [imported from a zip, installed from the themes
  repository, updated and removed](#installed-themes) like any other, and [`tools/ThemeCheck`](#checking-a-theme)
  checks the folder.

### Contrast checks

A variant is checked as it loads. Whatever fails is dropped with a log line, and the base's colour is
used instead.

| What | Least contrast | Against |
|---|---|---|
| The normal text, for each surface the theme sets | 4.5:1 | Window, panel and toolbar backgrounds. The **background** is dropped |
| Text colours the theme sets, or whose background it sets (`Themes/TextRule.cs`) | 4.5:1 | What the text is drawn on. The text colour is dropped first, and the background too if the base's text can't be read on it |
| Icon colours | 3:1 | The toolbar and window backgrounds |

The checks only look at what a theme sets. PolyTerm's own colours are held to them by a test
(`ThemeTokenContrastTests`): the text colours in Light, and the icon colours in Dark and Light. Dark's
text colours aren't yet: its error text is just under 4.5:1 on its banner.

### The licence file

A theme can carry its own licence text in `LICENSE.txt`, beside `theme.json`. It is for what the theme is
made of, such as icons or colours published under another open licence, and the `license` field names it. The
app doesn't need it: a theme without one loads as before, and the themes repository asks for one
([below](#checking-a-theme)).

- **The name is fixed:** `LICENSE.txt`, spelt that way. No other file is looked at, so a zip or a folder can't
  use the name to point elsewhere.
- **Plain UTF-8 text** of at most 64 KiB, which isn't only white space. Line breaks and tabs are the only
  control characters allowed, and nothing that doesn't show (a direction override, a zero-width space), so that
  nothing can be hidden in what people read. A byte order mark at the start is dropped.
- **A file that doesn't meet that is left out,** with the reason, and costs the theme nothing: it is named as a
  problem when importing, and the theme has no **Licence** button in Browse.
- **Shown as text.** **Licence** in Manage Themes opens it in a window where it can be selected and copied.
  Nothing in it is a link. An installed theme's file is read each time the button is used, and a link in its
  place isn't followed.

### Broken themes and limits

The same loader (`Themes/ThemeLoader.cs`) reads built-in and installed themes, and treats every theme as
untrusted. It never throws.

- **The whole theme is rejected,** with a warning in the log, if it isn't valid JSON, has another
  `formatVersion`, has no `id`, has neither variant, or is over a limit.
- **One entry is dropped,** with a warning, for an unknown colour name or icon ID, an invalid colour,
  or low contrast, and for a name, author, licence or description that is too long or has control or
  invisible formatting characters.
- **The theme gets the `classic` icons** if the set it names, or its own `icons.json`, can't be used.

| Limit | Value |
|---|---|
| `theme.json` size | 256 KiB |
| Entries in `colors` | 256 |
| Entries in `iconColors` | 512 |
| Characters in an ID, name, author or licence | 128 (an installed theme's ID: 64) |
| Characters in a description | 512 |
| `icons.json` | [The icon set limits](icon-sets.md#limits) |

## Checking a theme

`tools/ThemeCheck` checks a theme against the rules for the themes repository
([#563](https://github.com/pipedream-studios/PolyTerm/issues/563)). It uses the app's own loader, so it
needs the .NET SDK but no display. From the repository root:

```bash
dotnet run --project tools/ThemeCheck -- [--schemes <a folder of scheme folders>] <a theme's folder, or a folder of theme folders>
```

It exits with 0 if every theme is good, 1 if one isn't, and 2 if there was nothing to check. With
`--schemes` it checks the repository's `schemes/` folder as well ([below](#checking-a-terminal-scheme)), and
a scheme that fails is named `schemes/<id>` in the output. It is stricter than the app:

- Anything the app would refuse, drop or ignore is a problem, and so is an icon ID no built-in set has.
- The [ID rules for installed themes](#installed-themes) apply.
- `name` and `author` are required.
- **Licence.** `license` has to name licences the repository accepts: `MIT`, `ISC`, `BSD-2-Clause`,
  `BSD-3-Clause`, `Apache-2.0`, `CC0-1.0` or `CC-BY-4.0`, alone or joined by `AND` or `OR`, such as
  `MIT AND CC-BY-4.0` (no brackets, and no `WITH`). The folder needs a `LICENSE.txt` beside `theme.json`: UTF-8
  text of at most 64 KiB, with no control or invisible formatting characters. It should be the licence's text
  and the copyright notices of everything in the theme, such as icons from another pack. The check can't read
  it for you.
- **Files.** The folder holds `theme.json`, `LICENSE.txt` and, if the theme uses them, `icons.json` and an
  `icons/` folder. No other files, and no links.
- **Images.** The `icons/` folder holds plain files only, every one of them named by an icon in `icons.json`:
  an image nothing uses is a problem, and so is a folder or a link in it. Anything the app would refuse is
  reported with the app's reason, as are SVG files it can't draw. A PNG has to decode too: the app only reads a
  PNG's header when it loads a theme, and a file that passes that but is damaged shows the fallback icon
  without a word. The check reads every part of the file and that its pixels unpack to the size it says.
- **`theme.json`.** At most 32 KiB, and UTF-8 text without a byte order mark. Browse reads the themes
  repository's [index](#the-themes-repositorys-index), which holds each `theme.json` as text.
- **Size.** The themes in a folder, and the schemes if `--schemes` is given, have to take no more than 20 MiB
  together, counting every file. PolyTerm 1.3.x downloads the whole repository as one zip, refuses one over
  32 MiB, and then its Browse stops working for everyone, so there is room to spare. Later versions take one
  theme at a time and aren't held back by it.
- In a folder of themes, each name is used once, and a built-in theme's name isn't used.
- **Suggested terminal schemes.** A variant's `suggestedTerminalScheme` has to be the name of a built-in terminal
  scheme or of a scheme in the folder given to `--schemes`, spelt as it is there (the app ignores case, but the
  name is what settings store). Without `--schemes` only built-in names pass. The check reads the name from
  `theme.json` itself, so it doesn't depend on what the app does with a name it doesn't know.

Without the SDK, importing a zip of the theme in **Manage Themes…** shows what the app makes of it.

### Checking a terminal scheme

The same tool checks `schemes/<id>/` for the themes repository
([#675](https://github.com/pipedream-studios/PolyTerm/issues/675)), with
[the loader for `scheme.json`](#broken-schemes-and-limits) and the same strictness as for themes: anything the
loader refuses or logs is a problem, so is an unknown field.

- **About the scheme.** `name` (that isn't just the ID), `author` and `license` are required, and `license` follows
  the themes' [licence rule](#checking-a-theme).
- **Files.** The folder holds `scheme.json` and `LICENSE.txt`, which follows the themes' rule for it (UTF-8
  text, at most 64 KiB, no control or invisible characters, so no byte order mark). No other files, and no links.
- **`scheme.json`.** At most 32 KiB, and UTF-8 text without a byte order mark, as `theme.json`.
- **ID.** The ID is the folder's name and follows the [ID rules](#installed-schemes) (1 to 64 of `a-z`, `0-9` and `-`).
- **Unique names.** Each name is used once, ignoring case, and is not a built-in scheme's.
- **No theme's ID.** A scheme's zip is `<id>.zip`, as a theme's is, in the same release, so a scheme can't have a
  theme's ID. Name them apart, such as a theme `prism` and schemes `prism-dark` and `prism-light`.
- **Contrast.** The foreground on the background has to have a contrast ratio of at least **4.5:1**, the WCAG AA
  figure for text, worked out as for a theme's colours. The 16 ANSI colours aren't held to it, since a faint
  grey is often meant. Of the built-in schemes, which aren't checked, only Solarized Light (4.13:1) is below it.

### The themes repository's index

What the [themes repository](#adding-a-theme) publishes for Browse
([#628](https://github.com/pipedream-studios/PolyTerm/issues/628)). Each time a pull request is merged, a
workflow runs `tools/ThemeCheck` with `--publish`, which writes the files and publishes them as a GitHub release:

```bash
dotnet run --project tools/ThemeCheck -- [--schemes <folder of scheme folders>] --publish <empty output folder> --tag <release tag> <folder of theme folders>
```

It checks the themes (and the schemes, if `--schemes` is given) first, and writes nothing if one fails. What it writes:

- **`<id>.zip`** for each theme, with the theme's files at the top of the zip, which is what **Import from
  Zip…** reads. The same themes give the same zips.
- **`<id>.zip`** for each terminal scheme too
  ([#675](https://github.com/pipedream-studios/PolyTerm/issues/675)), holding `scheme.json` and `LICENSE.txt`,
  made the same way. No scheme has a theme's ID, so no two zips are called the same.
- **`index.json`**, which Browse downloads in place of the whole repository:

| Field | Meaning |
|---|---|
| `format` | The layout, `1`. PolyTerm refuses a higher number and asks the user to update. |
| `tag` | The release the zips are in. Browse takes each zip from that release, which never changes, so the index and the zips can't disagree. |
| `themes[].id` | The theme's ID, which is its folder's name. |
| `themes[].themeJson` | The theme's `theme.json`, as it is. The list (name, author, licence, colours, font) is read from it. |
| `themes[].ownIcons` | The theme has its own `icons.json`, so its icons need its zip. |
| `themes[].zip` | The zip's `name` (`<id>.zip`), `size` and `sha256`. The download is refused if it doesn't match. |
| `themes[].files` | Every file the theme installs, with `name`, `size` and `sha256` (lower-case hexadecimal). An installed theme that differs from these has an update. |
| `schemes[]` | The terminal schemes, beside `themes`, and left out if there are none. The format number stays `1`: versions from before schemes read only the fields they know and ignore this list, and an index without it has no schemes. |
| `schemes[].id` | The scheme's ID, which is its folder's name. No theme has the same ID. |
| `schemes[].schemeJson` | The scheme's `scheme.json`, as it is. The list (name, author, licence, colours) is read from it. |
| `schemes[].zip` | As for a theme: `<id>.zip`, `size` and `sha256`. |
| `schemes[].files` | `scheme.json` and `LICENSE.txt`, as for a theme's files. |

## Adding a theme

New themes go in [PolyTerm-Themes](https://github.com/pipedream-studios/PolyTerm-Themes), not in
PolyTerm. Its CONTRIBUTING.md says how.

**Test themes.** `tests/PolyTerm.App.Tests/TestThemes/` holds copies of PolyTerm Outline, Nord and
Solarized Light, which the tests load as installed themes. Nord and Solarized Light set every token and
Fluent name, and `TestThemesTests.cs` checks that they stay readable. **Adding a token** means giving it a
value in both, and in the themes in PolyTerm-Themes that set their own colours.

## Terminal schemes

A terminal colour scheme sets a terminal's foreground, background, cursor and selection colours and its 16
ANSI colours. The 11 built-in schemes (`TerminalColorScheme.BuiltIn`) stay built in. Other schemes are
installed ([#670](https://github.com/pipedream-studios/PolyTerm/issues/670)).

### Installed schemes

PolyTerm loads schemes from `terminal-schemes/<id>/` in its data folder when it starts
([#673](https://github.com/pipedream-studios/PolyTerm/issues/673)). Each folder holds `scheme.json` and
`LICENSE.txt`.

| System | Folder |
|---|---|
| Windows | `%AppData%\PolyTerm\terminal-schemes` |
| macOS | `~/Library/Application Support/PolyTerm/terminal-schemes` |
| Linux | `~/.config/PolyTerm/terminal-schemes` |

- **Where they appear.** After the built-in schemes, by name, in View → Terminal Appearance and in the
  connection editor's colour scheme list.
- **Settings store the name,** as for built-in schemes (`terminalColorScheme` in `settings.json`, and a
  connection's `colorScheme`), matched ignoring case.
- **A saved name that isn't installed,** such as a scheme that was removed, shows the default scheme, as an
  uninstalled theme does. It stays chosen, listed as "*name* (not installed)", and is saved again as it was, so
  the scheme comes back once it is installed again.
- **Names are unique.** A scheme whose name is a built-in scheme's is left out, with a warning, and so is one
  whose name another installed scheme has (the first by folder name stays).
- **The ID** follows the installed-theme rules (1 to 64 of `a-z`, `0-9` and `-`, and not a name Windows keeps
  for devices), and must be its folder's name.
- **`LICENSE.txt`** follows [the theme rules](#the-licence-file). The app doesn't need it to load the scheme.

### Schemes that themes name

A variant's [`suggestedTerminalScheme`](#format-v1) can name an installed scheme as well as a
built-in one ([#674](https://github.com/pipedream-studios/PolyTerm/issues/674)).

- **A name that isn't a scheme stays in the theme.** The loader only logs it (at Debug level, so an import doesn't
  list it as a problem), because
  whether the scheme is installed can change after the themes are read. Until it is installed, terminals that
  take the theme's scheme (Match theme, or a connection with none of its own) use the default scheme.
- **Installing the scheme later takes effect at once.** Open terminals that take the theme's scheme, or the
  installed scheme chosen in Terminal Appearance or on a connection, switch to it without a restart. A
  terminal's own zoom is kept.
- **Switching theme or variant** works for installed schemes as for built-in ones: the name of the variant now
  in use is looked up when a terminal is opened or its scheme is applied again.
- **Manage Themes** says, under a theme in its Installed list, when a scheme it suggests isn't installed, such
  as after Import from Zip…, because a zip holds only the theme. Each missing scheme is named once, whichever
  variants suggest it.

### Managing schemes

Manage Themes installs, updates and removes terminal schemes as it does themes
([#676](https://github.com/pipedream-studios/PolyTerm/issues/676)).

- **Themes or Terminal schemes.** The Installed and Browse tabs each have a switch between the two. It is one
  choice for both tabs, so it holds when switching tabs.
- **A scheme row** shows its name, whether it is built in or installed, its author and licence, a strip of its
  background, foreground and 16 colours, and a sample line drawn in it (a prompt, `ls` and some coloured output,
  in the terminal font). Screen readers get the name and details for the row, and "Colours of *name*" and
  "Sample of *name*" for the strip and the line.
- **Installed → Terminal schemes** lists the built-in schemes and then the installed ones. An installed one has
  **Licence** (if it has a `LICENSE.txt`) and **Remove…**, which asks first. Removing a scheme that is in use
  shows the default scheme in those terminals, and the settings that name it are kept, so it comes back if it is
  installed again.
- **Browse → Terminal schemes** lists the schemes in the themes repository's [index](#the-themes-repositorys-index),
  read from their `scheme.json`, with **Install**, or **Update…** (after asking) for an installed copy whose files
  differ, and **Licence**. A scheme this version can't use is left out, and the tab says how many were. Its zip
  is downloaded only for an install, an update or its licence, and is checked against the index's size and
  SHA-256 as a theme's is.
- **A theme brings its schemes.** A theme row in Browse says which schemes from the repository its variants
  suggest ("Brings the terminal schemes "Prism Dark" and "Prism Light""). Installing or updating the theme also
  installs or updates those, unless they are installed as the repository has them, and the result says so. A
  scheme that can't be downloaded or installed is listed as a problem, and doesn't undo the theme.
- **Removing a theme leaves its schemes installed,** since the settings or a connection may use them.
- **Import from Zip…** takes a scheme's zip (up to 1 MiB) as well as a theme's (up to 16 MiB): one with a `scheme.json` and no `theme.json`,
  at the top or in a folder there. It asks before replacing an installed scheme with the same ID.
- **Names stay unique.** A scheme isn't installed if an installed scheme with another ID already has its name,
  nor if a built-in scheme does.
- **Which scheme is in use** ([#681](https://github.com/pipedream-studios/PolyTerm/issues/681)). New terminals use the
  scheme chosen in Terminal Appearance or, for Match theme, the one the theme's variant in use suggests, or the default
  when that isn't installed. That scheme is shown in three places:
  - **Terminal Appearance** lists Match theme with the scheme it gives now, such as "Match theme (Prism Dark)", or
    "Match theme (Prism Light, not installed: default used)". The label follows a switch of theme or variant, or a
    scheme being installed, while the window is open.
  - **Manage Themes → Installed → Terminal schemes** marks the scheme new terminals use as **In use**. The mark follows a
    switch of theme or variant, and a scheme saved in Terminal Appearance.
  - **The connection editor** lists "Inherit" with what it gives, such as "Inherit (Prism Dark)". Choosing it still
    stores nothing on the connection.
- **Terminal Appearance** has **Get more…** beside the scheme list, which opens Manage Themes at Browse →
  Terminal schemes. When it closes, the list shows what is installed now, and the choice is kept.
- **Open terminals** switch as soon as a scheme they use is installed, updated or removed.

### `scheme.json`, format v1

```json
{
  "formatVersion": 1,
  "id": "prism-dark",
  "name": "Prism Dark",
  "author": "Someone",
  "license": "MIT",
  "description": "Night colours for Prism.",
  "colors": {
    "foreground": "#C0CAF5",
    "background": "#1A1B26",
    "cursor": "#C0CAF5",
    "selection": "#33467C",
    "ansi": [
      "#15161E", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#A9B1D6",
      "#414868", "#F7768E", "#9ECE6A", "#E0AF68", "#7AA2F7", "#BB9AF7", "#7DCFFF", "#C0CAF5"
    ]
  }
}
```

| Field | Required | Meaning |
|---|---|---|
| `formatVersion` | Yes | `1` |
| `id` | Yes | Names the scheme's folder (above) |
| `name` | No | What lists show and settings store. The ID if it is missing |
| `author`, `license`, `description` | No | About the scheme, shown with it |
| `colors.foreground`, `.background`, `.cursor`, `.selection` | Yes | `#RRGGBB` |
| `colors.ansi` | Yes | 16 colours, `#RRGGBB`: 0–7 normal, 8–15 bright |

### Broken schemes and limits

`Themes/TerminalSchemeLoader.cs` reads every scheme as untrusted and never throws. A scheme is one palette that
has to be whole, so unlike a theme nothing in its colours is dropped on its own.

- **The whole scheme is refused,** with a warning, if it isn't valid JSON, has another `formatVersion`, has no
  `id`, is missing a colour or has one that isn't `#RRGGBB` (no alpha: a terminal draws its colours opaque),
  hasn't exactly 16 ANSI colours, or has a name that is too long, starts or ends with a space, or has control or
  invisible formatting characters (the name is what settings store, so it isn't swapped for the ID).
- **An author, licence or description** that is too long or has such characters is dropped, with a warning.
- **Unknown fields** are ignored, with a log line.

| Limit | Value |
|---|---|
| `scheme.json` size | 32 KiB |
| Nesting | 4 levels |
| Characters in an ID | 128 (an installed scheme's ID: 64) |
| Characters in a name, author or licence | 128 |
| Characters in a description | 512 |
