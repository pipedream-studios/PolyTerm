#!/bin/zsh
# Feature census: how many files in each pack use each SVG feature (plain grep, no parsing).
cd /private/tmp/claude-501/s/719508074953/scratchpad/corpus
printf "%-20s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s\n" pack files grad clip mask filter use style class styleatt xform text image Illus Inksc Figma
for p in */; do p=${p%/}
  f=$(find $p/.git-clone -name '*.svg' -not -path '*/.git/*' | wc -l | tr -d ' ')
  c(){ find $p/.git-clone -name '*.svg' -not -path '*/.git/*' -print0 | xargs -0 grep -l -E -i "$1" 2>/dev/null | wc -l | tr -d ' '; }
  printf "%-20s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s %6s\n" $p $f "$(c '<(linear|radial)Gradient')" "$(c '<clipPath')" "$(c '<mask')" "$(c '<filter')" "$(c '<use[ >]')" "$(c '<style')" "$(c ' class=')" "$(c ' style=')" "$(c 'transform=')" "$(c '<text')" "$(c '<image')" "$(c 'Adobe Illustrator')" "$(c 'inkscape:version')" "$(c 'clip0_')"
done
