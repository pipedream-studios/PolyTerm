#!/bin/zsh
# summary.sh <results.tsv>: per pack counts. match <=2% differing pixels, near 2-6%, wrong >6%.
awk -F'\t' 'NR>1 { split($1,a,"__"); p=a[1]; n[p]++; T++
  if($2=="ok"){ d=$4+0; if(d<=2){m[p]++;M++} else if(d<=6){c[p]++;C++} else {w[p]++;W++} }
  else if($2=="refused"){r[p]++;R++} else {e[p]++;E++} }
 END{ printf "%-22s %5s %6s %6s %6s %8s %6s\n","pack","files","match","near","wrong","refused","error";
  for(p in n) printf "%-22s %5d %6d %6d %6d %8d %6d\n",p,n[p],m[p],c[p],w[p],r[p],e[p] | "sort";
  close("sort"); printf "%-22s %5d %6d %6d %6d %8d %6d\n","TOTAL",T,M,C,W,R,E }' $1
