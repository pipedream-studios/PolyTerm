# SVG icon spike (issue #571)

Throwaway code for the spike on how to read SVG icon files in themes. **Not for merging**, not in any
solution, never shipped. The findings are in the comments on the issue; this is how they were produced.

| File | What it does |
|---|---|
| `OwnSvg.cs`, `PathData.cs` | The own reader for a safe subset of SVG, and the control that draws it through Avalonia |
| `OwnSvgEffects.cs` | Reading masks and filter effects, with their limits |
| `SkiaPainter.cs`, `SkiaDrawOperation.cs` | The second way of drawing: straight onto the Skia canvas under Avalonia (a custom draw operation), which is what masks, filters and blend modes need. Switched on with `SPIKE_SKIA=1`. Has the draw-time layer budget |
| `FxStats.cs` | `fxstats` and `fxcost`: what real files use of masks and filters, and what drawing them costs, to choose the limits |
| `SvgSkiaRunner.cs` | The library option: Svg.Skia drawing to SkiaSharp (default and hardened settings) |
| `Program.cs` | `own` / `skia`: render every file in a list to the size of the reference and compare. `montage`, `stats`, `probe`, `one`, `recolour`, `defaults`, `api`, `apitype` |
| `Probe.cs`, `One.cs` | Security probes (external references, DTDs) and the one-file runner used for the denial-of-service checks |
| `cases/` | The hand-made test files: `micro/` (one construct each), `gradients/` (twelve gradient set-ups) |
| `scripts/` | Fetching the icon packs, the resvg reference renderer, the summary, and the hostile-file generator |

`scripts/pack-commits.txt` has the commit of each icon pack that was used (all fetched with a shallow, sparse clone).

Reference renderer: resvg through `@resvg/resvg-js` 2.6.2 in a `node:22-alpine` container, each file at 64 px on its
longer side. A drawing "matches" when at most 2% of its pixels differ by more than 48 (of 255) in any channel from the
reference, both drawn over mid grey; "near" is up to 6%; above that is "wrong". The scripts hold the author's scratch
paths: change them before use.

Level 3 is gradients, `use` and clip paths drawn through Avalonia's `DrawingContext`; level 5 adds masks, filters and
blend modes and needs `SPIKE_SKIA=1` (drawing on the Skia canvas). For files that use masks or filters the spike also
compared against Chromium (headless, in a `node:22-alpine` container with `apk add chromium`), because resvg draws some
filter effects differently from browsers. `compare dirA dirB id...` gives the share of differing pixels between two
folders of PNGs. `scripts/make-dos-files-fx.sh` writes the hostile files for masks and filters.

```
SvgSkiaVersion=5.0.0 by default:  dotnet build tools/SvgSpike -c Release
dotnet run --project tools/SvgSpike -c Release -- own  list.tsv refdir outdir results.tsv 3
SPIKE_SKIA=1 dotnet run --project tools/SvgSpike -c Release -- own list.tsv refdir outdir results.tsv 5
dotnet run --project tools/SvgSpike -c Release -- skia list.tsv refdir outdir results.tsv
```

`list.tsv` is `id<TAB>path`, and `refdir` holds `<id>.png` from the reference renderer.
