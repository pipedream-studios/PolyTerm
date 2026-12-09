#!/bin/zsh
# Writes the hostile test files used for the denial-of-service checks into the folder given as $1.
mkdir -p "$1" && cd "$1" || exit 1
H='<svg xmlns="http://www.w3.org/2000/svg" xmlns:xlink="http://www.w3.org/1999/xlink" viewBox="0 0 32 32">'
for n in 30 500 5000 100000; do { printf '%s' "$H"; yes '<g>' | head -n $n | tr -d '\n'; printf '<rect width="10" height="10" fill="#c00"/>'; yes '</g>' | head -n $n | tr -d '\n'; printf '</svg>'; } > deep-$n.svg; done
{ printf '<!DOCTYPE svg [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;"><!ENTITY c "&b;&b;&b;&b;&b;&b;&b;&b;&b;&b;"><!ENTITY d "&c;&c;&c;&c;&c;&c;&c;&c;&c;&c;"><!ENTITY e "&d;&d;&d;&d;&d;&d;&d;&d;&d;&d;"><!ENTITY f "&e;&e;&e;&e;&e;&e;&e;&e;&e;&e;"><!ENTITY g "&f;&f;&f;&f;&f;&f;&f;&f;&f;&f;"><!ENTITY h "&g;&g;&g;&g;&g;&g;&g;&g;&g;&g;"><!ENTITY i "&h;&h;&h;&h;&h;&h;&h;&h;&h;&h;">]>%s<desc>&i;</desc><rect width="10" height="10"/></svg>' "$H"; } > laughs.svg
{ printf '%s' "$H"; yes '<rect width="1" height="1" fill="#c00"/>' | head -n 300000 | tr -d '\n'; printf '</svg>'; } > many-300k.svg
for levels in 7 8; do { printf '%s<defs><rect id="a0" width="1" height="1"/>' "$H"; for i in $(seq 1 $levels); do printf '<g id="a%d">' $i; for j in 1 2 3 4 5 6 7 8 9 10; do printf '<use href="#a%d"/>' $((i-1)); done; printf '</g>'; done; printf '</defs><use href="#a%d"/></svg>' $levels; } > use-fanout$([ $levels = 7 ] && echo 7 || echo "").svg; done
printf '%s<g id="a"><use href="#a"/></g></svg>' "$H" > use-cycle.svg
{ printf '%s<path d="M0 0' "$H"; yes ' l1 1l-1 0' | head -n 800000 | tr -d '\n'; printf '" stroke="#c00" fill="none"/></svg>'; } > path-8mb.svg
printf '%s<path d="M0 16H1000000" stroke="#c00" stroke-width="4" stroke-dasharray="0.001" fill="none"/></svg>' "$H" > dash.svg
{ printf '%s<defs><linearGradient id="g">' "$H"; yes '<stop offset="0.5" stop-color="#c00"/>' | head -n 200000 | tr -d '\n'; printf '</linearGradient></defs><rect width="32" height="32" fill="url(#g)"/></svg>'; } > stops-200k.svg
printf '%s<defs><filter id="f" x="-1000" y="-1000" width="3000" height="3000"><feGaussianBlur stdDeviation="100000"/></filter></defs><rect width="32" height="32" fill="#c00" filter="url(#f)"/></svg>' "$H" > blur.svg
printf '<svg xmlns="http://www.w3.org/2000/svg" width="1000000000" height="1000000000" viewBox="0 0 32 32"><rect width="32" height="32" fill="#c00"/></svg>' > giant-size.svg
{ printf '%s<style>' "$H"; yes 'a b c d e f g h i j k l m n o p{fill:#c00}' | head -n 100000 | tr -d '\n'; printf '</style><rect width="32" height="32"/></svg>'; } > css-100k.svg
