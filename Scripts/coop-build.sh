#!/bin/bash
# LunaCoop: build client + server on macOS and package GameData.
#
# Usage:
#   Scripts/coop-build.sh                 # build + package into dist/
#   Scripts/coop-build.sh --deploy A B    # also install into ~/KSP-test/KSP-A and KSP-B,
#                                         # and copy the server into ~/KSP-test/server
#
# Prerequisites (one time):
#   - KSP managed DLLs copied into External/KSPLibraries/ (from KSP.app/Contents/Resources/Data/Managed)
#   - NuGet packages unpacked into External/Nuget/<Id>.<Version>/ (see LmpClient/packages.config)
#   - .NET SDK in ~/.dotnet, Mono msbuild on PATH
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CONFIG="${CONFIG:-Release}"
DOTNET="${DOTNET:-$HOME/.dotnet/dotnet}"
TEST_ROOT="${TEST_ROOT:-$HOME/KSP-test}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

cd "$ROOT"

echo "== Building client ($CONFIG)"
msbuild LmpClient/LmpClient.csproj -p:Configuration="$CONFIG" -v:m -nologo | grep -E "error|->" || true
test "${PIPESTATUS[0]}" -eq 0

echo "== Building server ($CONFIG)"
"$DOTNET" build Server/Server.csproj -c "$CONFIG" -v:q -nologo | grep -E "error|Build succeeded" || true

DIST="$ROOT/dist"
GD="$DIST/GameData"
rm -rf "$DIST"
mkdir -p "$GD/LunaMultiplayer/Plugins" "$GD/LunaMultiplayer/Button" "$GD/LunaMultiplayer/Localization" \
         "$GD/LunaMultiplayer/PartSync" "$GD/LunaMultiplayer/Icons" "$GD/LunaMultiplayer/Flags" "$GD/000_Harmony"

echo "== Packaging GameData"
CLIENT_BIN="LmpClient/bin/$CONFIG"
cp "$CLIENT_BIN"/*.dll "$GD/LunaMultiplayer/Plugins/"
# No Newtonsoft.Json: the client never uses it, and KSP's addon loader logs an error for it on every scene change.
rm -f "$GD/LunaMultiplayer/Plugins/Newtonsoft.Json.dll"
for p in System.Buffers.4.5.1/lib/net461/System.Buffers.dll \
         System.Memory.4.5.4/lib/net461/System.Memory.dll \
         System.Numerics.Vectors.4.5.0/lib/net46/System.Numerics.Vectors.dll \
         System.Runtime.CompilerServices.Unsafe.4.5.3/lib/net461/System.Runtime.CompilerServices.Unsafe.dll; do
  cp "External/Nuget/$p" "$GD/LunaMultiplayer/Plugins/"
done
cp External/Dependencies/*.dll "$GD/LunaMultiplayer/Plugins/"
cp -R External/Dependencies/Harmony/000_Harmony/. "$GD/000_Harmony/"
cp LmpClient/Resources/*.png "$GD/LunaMultiplayer/Button/"
cp -R LmpClient/Localization/XML/. "$GD/LunaMultiplayer/Localization/"
cp -R LmpClient/ModuleStore/XML/. "$GD/LunaMultiplayer/PartSync/"
cp -R LmpClient/Resources/Icons/. "$GD/LunaMultiplayer/Icons/"
cp -R LmpClient/Resources/Flags/. "$GD/LunaMultiplayer/Flags/"
cp LunaMultiplayer.version "$GD/LunaMultiplayer/"

mkdir -p "$DIST/Server"
rsync -a --exclude Config --exclude Universe --exclude logs "Server/bin/$CONFIG/net10.0/" "$DIST/Server/"

(cd "$DIST" && zip -qr LunaCoop-GameData.zip GameData && zip -qr LunaCoop-Server.zip Server)
echo "== Packaged: $DIST/LunaCoop-GameData.zip, $DIST/LunaCoop-Server.zip"

if [[ "${1:-}" == "--deploy" ]]; then
  shift
  for inst in "$@"; do
    KSP="$TEST_ROOT/KSP-$inst"
    test -d "$KSP/GameData" || { echo "missing $KSP"; exit 1; }
    # Keep each instance's own client settings (player name etc.)
    rsync -a --exclude Data "$GD/LunaMultiplayer/" "$KSP/GameData/LunaMultiplayer/"
    rsync -a "$GD/000_Harmony/" "$KSP/GameData/000_Harmony/"
    echo "== Deployed client to $KSP"
  done
  # The test server runs a Debug build so that it can simulate lag and loss (see DebugSettings.xml).
  "$DOTNET" build Server/Server.csproj -c Debug -v:q -nologo | grep -E "error|Build succeeded" || true
  rsync -a --exclude Config --exclude Universe --exclude logs --exclude '*.pid' "Server/bin/Debug/net10.0/" "$TEST_ROOT/server/"
  echo "== Deployed debug server to $TEST_ROOT/server (restart it to load)"
fi
