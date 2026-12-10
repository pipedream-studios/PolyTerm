# SVG golden files

Real icons for `SvgGoldenTests` (issue #603). Each `<pack>-<name>.svg` is an unchanged copy of a file from an open icon
pack; the `.png` beside it is the picture resvg draws of it, 64 pixels on the longer side, with `currentColor` black. The
tests draw the file with PolyTerm's own reader and painter and compare by number: at most 2% of the pixels may differ by
more than 48 of 255 in some channel, both over mid grey (`SvgPictureCompare`).

The licence of each pack is in `licences/<pack>.txt`, copied from the repository at the commit named below. These files
are test data only and are not shipped.

| Pack | Repository, at commit | Licence | Files | What they cover |
| --- | --- | --- | --- | --- |
| `lucide` | `lucide-icons/lucide` @ `c7977adf07596b573bb01ff83e9c29501d1e341b` | ISC (and MIT for the Feather parts) | `terminal`, `server`, `folder-open`, `network` | Outline strokes in `currentColor`, round joins and caps |
| `tabler` | `tabler/tabler-icons` @ `ee6275cfcf4b3b656d5615ec1f0916053fe626a5` | MIT | `plug-connected`, `terminal-2`, `device-desktop-filled` | Outline and filled |
| `phosphor` | `phosphor-icons/core` @ `2b75f3ad12b420c9504ef05df8d2564a28f8500e` | MIT | `terminal-window`, `hard-drives` | Fills with arcs |
| `bootstrap` | `twbs/icons` @ `6cfbca3118744b2f112eec7620aaf6fd0ec11465` | MIT | `hdd-network`, `shield-lock-fill`, `terminal-fill` | `evenodd` fills |
| `heroicons` | `tailwindlabs/heroicons` @ `616b7a4dbbf3d011760af8066262cd5c6b3868f3` | MIT | `server-stack-solid`, `command-line-solid`, `server-stack-outline` | `evenodd`, outline and solid |
| `octicons` | `primer/octicons` @ `3f36397ea8dc694ec2e5f10440a8a1baa19acaa7` | MIT | `server-24`, `terminal-24`, `key-24` | Fills in a fixed colour |
| `iconoir` | `iconoir-icons/iconoir` @ `39834e3f193bc0cca2c36bebb6a650471977433d` | MIT | `rhombus-arrow-right`, `priority-high`, `send-diagonal`, `design-nib`, `database-settings` | Clip paths, dashes |
| `radix` | `radix-ui/icons` @ `112af91ad275a63c3a29b0da2588342af74ef9bf` | MIT | `panel-left`, `panel-bottom`, `gear`, `lock-closed` | Luminance masks |
| `devicon` | `devicons/devicon` @ `32fe1d3b3f36ad11f90ab94f7db59738139c2bf6` | MIT | `vscode`, `bootstrap`, `lovable`, `memcached`, `jekyll`, `starship`, `poetry`, `odin`, `labview`, `markdown`, `python` | Linear and radial gradients, masks, filters (blur, offset, colour matrix, flood, blend), blend modes |

The devicon files are logos. The licence covers the files; the marks in them belong to their owners, and they are here
only to test drawing.

## Adding or changing one

1. Copy the file unchanged from a pack whose licence allows it (MIT, ISC, BSD, Apache-2.0, CC0), name it `<pack>-<name>.svg`,
   and add the pack's licence to `licences/` and a row to the table above if it is a new pack.
2. Make the reference with resvg (resvg-js, `fitTo` 64 pixels on the longer side, no background). resvg is a poor referee
   for filters: it draws `feMorphology` a pixel off and ends a filter region a pixel late. Where the painter disagrees on a
   file that uses filters, make the reference with headless Chromium (the SVG shown as an `img`, screenshot) and say so here.
3. `dotnet test --project tests/PolyTerm.App.Tests --filter-class "*SvgGoldenTests"`.
