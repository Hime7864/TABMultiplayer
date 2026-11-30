#!/usr/bin/env bash
# Builds the mod and the launcher and assembles dist/TABMP-<version>/ (what goes into LS2 on the user's PC) and the
# tester zip dist/TABMP-<version>-woven.zip.
# Needs (not in git): refs/DXVision.woven.dll (the woven engine from LS2\engine\DXVision.TABMP.dll, to compile against)
# and lib/0Harmony.dll + lib/Mono.Cecil.dll (from a delivered dist).
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
VER=$(grep -oP 'Version = "\K[^"]+' mod/TABMP.LS2/TABMP/ModInfo.cs)
OUT=dist/TABMP-$VER
rm -rf "./$OUT"; mkdir -p "$OUT"
dotnet build -c Release mod/TABMP.LS2.Launcher/TABMP.LS2.Launcher.csproj -v q -nologo 2>&1 | grep -E " error |Error\(s\)" | sort -u
B=mod/TABMP.LS2.Launcher/bin/Release/net48
cp "$B/They Are Billions Unofficial Multiplayer Mod.exe" "$B/TABMP.Multiplayer.dll" lib/0Harmony.dll lib/Mono.Cecil.dll "$OUT/"
cp mod/dist-files/* "$OUT/"
(cd "$OUT" && zip -q -X -r "../TABMP-$VER-woven.zip" .)
(cd "$OUT" && md5sum *)
echo "== $OUT"
