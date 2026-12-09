// Like ref.mjs, but safe against resvg panics: skips ids already done, and records the id being drawn so a crash can be blamed on it.
import { Resvg } from '@resvg/resvg-js';
import fs from 'node:fs';
const [tsv, out] = process.argv.slice(2);
const lines = fs.readFileSync(tsv, 'utf8').split('\n').filter(Boolean);
let ok = 0, bad = 0, skipped = 0;
for (const line of lines) {
  const [id, file] = line.split('\t');
  if (fs.existsSync(`${out}/${id}.png`) || fs.existsSync(`${out}/${id}.err`)) { skipped++; continue; }
  fs.writeFileSync(`${out}/.current`, id);
  try {
    const svg = fs.readFileSync(file);
    const probe = new Resvg(svg, { font: { loadSystemFonts: false } });
    const zoom = 64 / Math.max(probe.width, probe.height);
    const r = new Resvg(svg, { fitTo: { mode: 'zoom', value: zoom }, font: { loadSystemFonts: false } });
    fs.writeFileSync(`${out}/${id}.png`, r.render().asPng());
    ok++;
  } catch (e) {
    fs.writeFileSync(`${out}/${id}.err`, String(e.message ?? e));
    bad++;
  }
}
console.log(`resvg: ${ok} rendered, ${bad} failed, ${skipped} already done`);
