# Themes

A theme sets the colours and the icons together
([#442](https://github.com/pipedream-studios/PolyTerm/issues/442)). The user picks one in
View → Theme, or in the command palette ("Theme: …"). Switching applies while the app runs, and the
choice is saved. Colours of one theme can't be mixed with the icons of another.

Terminals have their own colour schemes (View → Terminal Appearance), which themes don't change.
The macOS menu bar and the window title bars stay native. Fluent's own controls, such as buttons,
text boxes, popups and menus, take the accent but otherwise mostly keep Fluent's Dark or Light
colours.

## Built-in themes

| ID | Name | Variants | Icons |
|---|---|---|---|
| `polyterm` | PolyTerm (the default) | Dark and Light | `classic` |
| `polyterm-outline` | PolyTerm Outline | Dark and Light, in PolyTerm's own colours | `lucide` |
| `nord` | Nord | Dark | `lucide` |
| `solarized-light` | Solarized Light | Light | `lucide` |

**The default theme keeps the look users know.** Changing it takes a decision.

## Dark, Light and System Default

This is a separate choice, under the themes in View → Theme. A theme with both variants shows the
one chosen, and **System Default** (what a new install gets) follows the system setting. A theme with
one variant shows that one: the choice is greyed out, and kept for other themes.

In `settings.json`, `theme` holds the theme's ID and `themeVariant` holds `Dark`, `Light` or
`Default`. An ID that no theme has falls back to `polyterm`; the saved value stays until the user
picks a theme.

## Format v1

A theme is a folder: `theme.json`, and optionally the theme's own `icons.json`. The built-in ones are
in `src/PolyTerm.App/Assets/Themes/`. A theme is data only. No XAML is ever loaded.

```json
{
  "formatVersion": 1,
  "id": "example",
  "name": "Example",
  "icons": "lucide",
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
| `icons` | No | A built-in icon set's ID, or `"./icons.json"` for the theme's own ([format](icon-sets.md)). `classic` if left out |
| `variants` | Yes | `dark`, `light` or both |
| `…colors` | No | Colours by name, laid over the base's own |
| `…iconColors` | No | A colour for single icons, by [icon ID](icon-sets.md#ids) |
| `…suggestedTerminalScheme` | No | A terminal scheme that suits the variant. Not used yet ([#456](https://github.com/pipedream-studios/PolyTerm/issues/456)) |

Colours are written `#RRGGBB` or `#AARRGGBB`. Unknown sections are ignored with a log line, so that
later additions (such as `fonts`) don't break older versions.

### Colour names

- **PolyTerm's tokens:** every `PolyTerm.…` name in `src/PolyTerm.App/Themes/Tokens.axaml`.
- **These Fluent colours:**

| Name | What it colours |
|---|---|
| `Fluent.Accent` | Checkboxes, the selected tab's line, selections and other highlights. Fluent's darker and lighter shades are derived from it |
| `Fluent.WindowBackground` | Windows and dialogs |
| `Fluent.PanelBackground` | Panels such as the SFTP browser, including lists |
| `Fluent.ChromeBackground` | The toolbar |
| `Fluent.Divider` | Divider lines |
| `Fluent.TextMuted` | Secondary text |

The normal text colour can't be set: it comes from the variant's base, white on Dark and black on
Light. Anything a variant leaves out keeps the base's colour.

### Icon colours

An icon with an entry in `iconColors` is drawn in that colour wherever its ID appears. Without one it
takes the text colour. Colour emoji keep their own colours. For Record and Resume, an entry wins over
the `PolyTerm.Recording.Active` token. While disabled, an icon with its own colour is faded.

### Contrast checks

A variant is checked as it loads. Whatever fails is dropped with a log line, and the base's colour is
used instead.

| What | Least contrast | Against |
|---|---|---|
| The normal text, for each surface the theme sets | 4.5:1 | Window, panel and toolbar backgrounds. The **background** is dropped |
| Text colours the theme sets, or whose background it sets (`Themes/TextRule.cs`) | 4.5:1 | What the text is drawn on. The text colour is dropped first, and the background too if the base's text can't be read on it |
| Icon colours | 3:1 | The toolbar and window backgrounds |

The checks only look at what a theme sets. PolyTerm's own colours aren't held to them yet.

### Broken themes and limits

The same loader (`Themes/ThemeLoader.cs`) is meant for user-supplied themes later, so it treats every
theme as untrusted. It never throws.

- **The whole theme is rejected,** with a warning in the log, if it isn't valid JSON, has another
  `formatVersion`, has no `id`, has neither variant, or is over a limit.
- **One entry is dropped,** with a warning, for an unknown colour name or icon ID, an invalid colour,
  or low contrast.
- **The theme gets the `classic` icons** if the set it names, or its own `icons.json`, can't be used.

| Limit | Value |
|---|---|
| `theme.json` size | 256 KiB |
| Entries in `colors` | 256 |
| Entries in `iconColors` | 512 |
| Characters in an ID or name | 128 |
| `icons.json` | [The icon set limits](icon-sets.md#limits) |

## Adding a built-in theme

1. Add `src/PolyTerm.App/Assets/Themes/<id>/theme.json`, with the folder named after the ID.
2. Add the ID to `Themes/BuiltInThemes.cs`.
3. Run `PolyTerm.App.Tests`. A built-in theme must load with nothing dropped.

For a theme with colours of its own, set every token and Fluent name, and add it to the readability
tests in `BuiltInThemesTests.cs`. **Adding a token** means giving it a value in each of those themes.
