#!/bin/zsh
# Fetches the SVG icon packs used by the spike, each into its own folder under corpus/.
# Usage: fetch.sh <name> <repo url> <path inside repo>...
set -u
root=/private/tmp/claude-501/s/719508074953/scratchpad/corpus
name=$1; url=$2; shift 2
dest=$root/$name
[ -d $dest/.git ] && { echo "$name: already there"; exit 0; }
mkdir -p $dest
git clone -q --depth 1 --filter=blob:none --no-checkout $url $dest/.git-clone 2>&1 | tail -2
cd $dest/.git-clone || exit 1
git sparse-checkout set --no-cone "$@" 2>&1 | tail -1
git checkout -q 2>&1 | tail -2
echo "$name: $(git rev-parse --short HEAD) $(git log -1 --format=%cs) files=$(find . -name '*.svg' -not -path './.git/*' | wc -l | tr -d ' ')"
