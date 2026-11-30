cd /d/GitHub/CrashBandicoot-Launcher/artifacts/pal
dotnet build boot -c Debug -v q -nologo 2>&1 | grep -E "rror CS|Errori"
dotnet boot/bin/Debug/net10.0-windows/boot.dll recomp | tail -1
cp game/src/main.cs main.eu.orig.cs
python -I scripts/gen_pal_post.py main.eu.orig.cs main.eu.post1.cs && python -I scripts/jrtables.py main.eu.post1.cs game/src/main.cs eu/SCES_003.44
dotnet boot/bin/Debug/net10.0-windows/boot.dll post empty.patch 2C0 && dotnet boot/bin/Debug/net10.0-windows/boot.dll compile 2>&1 | tail -3
