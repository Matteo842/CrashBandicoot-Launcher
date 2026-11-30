# usage: runshot.sh seconds shot_at1 shot_at2 ...
cd /d/GitHub/CrashBandicoot-Launcher/artifacts/pal
secs=$1; shift
dotnet boot/bin/Debug/net10.0-windows/boot.dll run $secs $PRESS > run.out 2>&1 &
sleep 3
pid=$(cat run.pid)
prev=0
for t in "$@"; do sleep $((t-prev)); prev=$t; powershell -NoProfile -ExecutionPolicy Bypass -File scripts/shot.ps1 -Pid2 $pid -Out "shots/t$t.png"; done
wait
