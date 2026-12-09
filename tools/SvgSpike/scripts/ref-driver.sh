#!/bin/sh
# Re-runs ref2.mjs until it finishes; a crash is blamed on the id in .current.
tsv=$1; out=$2
n=0
while [ $n -lt 200 ]; do
  node ref2.mjs $tsv $out && break
  id=$(cat $out/.current)
  echo "crash on $id" 
  echo "resvg crashed" > $out/$id.err
  n=$((n+1))
done
