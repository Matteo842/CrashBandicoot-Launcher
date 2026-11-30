cd /d/GitHub/CrashBandicoot-Launcher/artifacts/pal
J=""; for t in $(seq 9 2 27); do J="$J $t:x"; done
: > sweep/results.txt
for L in ${LEVELS:-3 4 5 6 7 8 9 10 12 14 15 17 18 19 20 21 22 23 24 25 26 27 28 29 30 31 32 33 34 35 36 37 40 41 42 44 46 51 52 55 56 57}; do
  rm -f shots/*.png
  PAL_LEVEL=$L PRESS="8:up:22 $J" bash scripts/runshot.sh 32 22 >/dev/null 2>&1
  cp run.out sweep/run_$L.out; [ -f shots/t22.png ] && cp shots/t22.png sweep/shot_$L.png
  if grep -q CRASH run.out; then r="CRASH $(grep -m1 CRASH run.out | cut -c1-160) | $(grep -m1 ' at Recompiled' run.out | sed 's/ in .*//')"; elif grep -q TIMEOUT run.out; then r=alive; else r="EXIT? $(tail -1 run.out | cut -c1-120)"; fi
  echo "$L $r" | tee -a sweep/results.txt
done
echo SWEEP DONE >> sweep/results.txt
