#!/bin/zsh
# Writes hostile files aimed at masks and filter effects into the folder given as $1 (see make-dos-files.sh for the rest).
# The "-max" files are the heaviest the spike's limits allow: they must be drawn, and quickly.
mkdir -p "$1" && cd "$1" || exit 1
H='<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 32 32">'

# Many filtered siblings: each one is a layer and a blur.
{ printf '%s<defs><filter id="f"><feGaussianBlur stdDeviation="20"/></filter></defs>' "$H"; yes '<rect width="30" height="30" fill="#c00" filter="url(#f)"/>' | head -n 3000 | tr -d '\n'; printf '</svg>'; } > fx-siblings-3000.svg
# 1000 elements with the largest blur and morphology radius of the spike's first limits (200 and 32).
{ printf '%s<defs><filter id="f" x="-5" y="-5" width="11" height="11"><feGaussianBlur stdDeviation="200"/><feMorphology operator="dilate" radius="32"/></filter></defs>' "$H"; yes '<rect width="30" height="30" fill="#c00" filter="url(#f)"/>' | head -n 1000 | tr -d '\n'; printf '</svg>'; } > fx-biggest-1000.svg
# The heaviest the limits allow: 128 filtered elements, each with a blur as wide as the drawing (32 of 32), a morphology of 4 and a region 11 times the box.
{ printf '%s<defs><filter id="f" x="-5" y="-5" width="11" height="11"><feGaussianBlur stdDeviation="32"/><feMorphology operator="dilate" radius="4"/></filter></defs>' "$H"; yes '<rect width="30" height="30" fill="#c00" filter="url(#f)"/>' | head -n 128 | tr -d '\n'; printf '</svg>'; } > fx-heaviest-max.svg
# The same, nested as deep as the limits allow (4), then one level more (refused).
for depth in 4 5; do { printf '%s<defs><filter id="f" x="-5" y="-5" width="11" height="11"><feGaussianBlur stdDeviation="32"/><feMorphology operator="dilate" radius="4"/></filter></defs>' "$H"; yes '<g filter="url(#f)">' | head -n $depth | tr -d '\n'; printf '<rect width="30" height="30" fill="#c00"/>'; yes '</g>' | head -n $depth | tr -d '\n'; printf '</svg>'; } > fx-nested-$depth.svg; done
# A filter graph where every primitive uses the previous result twice: 2^24 paths if the graph is walked as a tree.
{ printf '%s<defs><filter id="f"><feOffset dx="1" result="r0"/>' "$H"; for i in $(seq 1 23); do printf '<feComposite in="r%d" in2="r%d" operator="arithmetic" k1="0" k2="0.5" k3="0.5" k4="0" result="r%d"/>' $((i-1)) $((i-1)) $i; done; printf '</filter></defs><rect width="30" height="30" fill="#c00" filter="url(#f)"/></svg>'; } > fx-graph-2pow24.svg
# The largest graph the limit allows (tree size 127): six levels of doubling.
{ printf '%s<defs><filter id="f"><feOffset dx="1" result="r0"/>' "$H"; for i in $(seq 1 5); do printf '<feComposite in="r%d" in2="r%d" operator="arithmetic" k1="0" k2="0.5" k3="0.5" k4="0" result="r%d"/>' $((i-1)) $((i-1)) $i; done; printf '</filter></defs><rect width="30" height="30" fill="#c00" filter="url(#f)"/></svg>'; } > fx-graph-max.svg
# 24 merges of 16 inputs each, all naming earlier results.
{ printf '%s<defs><filter id="f"><feOffset dx="1" result="r0"/>' "$H"; for i in $(seq 1 23); do printf '<feMerge result="r%d">' $i; for j in $(seq 1 16); do printf '<feMergeNode in="r%d"/>' $((i-1)); done; printf '</feMerge>'; done; printf '</filter></defs><rect width="30" height="30" fill="#c00" filter="url(#f)"/></svg>'; } > fx-merge-16x23.svg
# A filter region of a billion user units.
printf '%s<defs><filter id="f" filterUnits="userSpaceOnUse" x="-1000000000" y="-1000000000" width="2000000000" height="2000000000"><feGaussianBlur stdDeviation="32"/></filter></defs><rect width="30" height="30" fill="#c00" filter="url(#f)"/></svg>' "$H" > fx-region-1e9.svg
# A mask that uses itself, and a chain of masks (each mask's content is masked by the next).
printf '%s<defs><mask id="m"><rect width="32" height="32" fill="#fff" mask="url(#m)"/></mask></defs><rect width="30" height="30" fill="#c00" mask="url(#m)"/></svg>' "$H" > fx-mask-self.svg
{ printf '%s<defs>' "$H"; for i in $(seq 1 30); do printf '<mask id="m%d"><rect width="32" height="32" fill="#fff" mask="url(#m%d)"/></mask>' $i $((i+1)); done; printf '<mask id="m31"><rect width="32" height="32" fill="#fff"/></mask></defs><rect width="30" height="30" fill="#c00" mask="url(#m1)"/></svg>'; } > fx-mask-chain-30.svg
# One mask used by 2000 elements, and a mask whose content is 2000 elements used by 2000 elements.
{ printf '%s<defs><mask id="m"><rect width="32" height="32" fill="#fff"/></mask></defs>' "$H"; yes '<rect width="30" height="30" fill="#c00" mask="url(#m)"/>' | head -n 2000 | tr -d '\n'; printf '</svg>'; } > fx-mask-reuse-2000.svg
{ printf '%s<defs><mask id="m">' "$H"; yes '<rect width="3" height="3" fill="#fff"/>' | head -n 2000 | tr -d '\n'; printf '</mask></defs>'; yes '<rect width="30" height="30" fill="#c00" mask="url(#m)"/>' | head -n 2000 | tr -d '\n'; printf '</svg>'; } > fx-mask-fanout-2000x2000.svg
# The heaviest masks the limits allow: 128 masked elements, each mask holding 30 elements, nested masks 24 deep for the last.
{ printf '%s<defs><mask id="m">' "$H"; yes '<rect width="30" height="30" fill="#fff" opacity="0.5"/>' | head -n 30 | tr -d '\n'; printf '</mask></defs>'; yes '<g opacity="0.9"><rect width="30" height="30" fill="#c00" mask="url(#m)"/></g>' | head -n 120 | tr -d '\n'; printf '</svg>'; } > fx-mask-max.svg
# Nested opacity groups, deeper than the painter's layer cap.
{ printf '%s' "$H"; yes '<g opacity="0.99">' | head -n 30 | tr -d '\n'; printf '<rect width="30" height="30" fill="#c00"/>'; yes '</g>' | head -n 30 | tr -d '\n'; printf '</svg>'; } > fx-layers-30.svg
# 3000 sibling groups, each with opacity (these are layers too).
{ printf '%s' "$H"; yes '<g opacity="0.5"><rect width="30" height="30" fill="#c00"/></g>' | head -n 3000 | tr -d '\n'; printf '</svg>'; } > fx-opacity-3000.svg
# A filter with more primitives than allowed, and 80 uses of a filtered group nested through <use>.
{ printf '%s<defs><filter id="f">' "$H"; yes '<feOffset dx="1"/>' | head -n 40 | tr -d '\n'; printf '</filter></defs><rect width="30" height="30" fill="#c00" filter="url(#f)"/></svg>'; } > fx-prims-40.svg
{ printf '%s<defs><filter id="f"><feGaussianBlur stdDeviation="1"/></filter><g id="a0" filter="url(#f)"><rect width="30" height="30" fill="#c00"/></g>' "$H"; for i in $(seq 1 7); do printf '<g id="a%d" filter="url(#f)">' $i; for j in 1 2 3 4 5 6 7 8 9 10; do printf '<use href="#a%d"/>' $((i-1)); done; printf '</g>'; done; printf '</defs><use href="#a7"/></svg>'; } > fx-use-filter-fanout.svg
